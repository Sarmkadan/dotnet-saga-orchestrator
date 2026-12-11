#nullable enable
// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SagaOrchestrator.Configuration;
using SagaOrchestrator.Core.Domain.Enums;
using SagaOrchestrator.Core.Domain.Models;
using SagaOrchestrator.Data.Repositories;

namespace SagaOrchestrator.Application.Services;

/// <summary>
/// Handles compensation (rollback) logic for failed sagas. Supports multiple
/// compensation strategies: reverse-order, forward-order, from-failure-point, and parallel.
/// </summary>
public class CompensationHandler
{
    private readonly ICompensationTransactionRepository _compensationRepository;
    private readonly ISagaStepRepository _stepRepository;
    private readonly ILogger<CompensationHandler> _logger;
    private readonly SagaOptions _options;

    /// <summary>
    /// Initializes a new instance of the <see cref="CompensationHandler"/> class.
    /// </summary>
    public CompensationHandler(
        ICompensationTransactionRepository compensationRepository,
        ISagaStepRepository stepRepository,
        ILogger<CompensationHandler> logger,
        IOptions<SagaOptions> options)
    {
        _compensationRepository = compensationRepository ?? throw new ArgumentNullException(nameof(compensationRepository));
        _stepRepository = stepRepository ?? throw new ArgumentNullException(nameof(stepRepository));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _options = options?.Value ?? new SagaOptions();
    }

    /// <summary>
    /// Executes compensation for a failed saga using the strategy defined in its definition.
    /// </summary>
    /// <param name="saga">The saga that requires compensation.</param>
    /// <param name="steps">All steps of the saga.</param>
    /// <param name="cancellationToken">Token to cancel compensation. Checked before each step is started.</param>
    /// <returns>The number of steps whose compensation failed; 0 when every compensation succeeded.</returns>
    /// <exception cref="OperationCanceledException">
    /// <paramref name="cancellationToken"/> was cancelled; steps not yet started are left uncompensated.
    /// </exception>
    public async Task<int> CompensateAsync(Saga saga, List<SagaStep> steps, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(saga);
        ArgumentNullException.ThrowIfNull(steps);

        var strategy = saga.Definition?.CompensationStrategy ?? CompensationStrategy.ReverseOrder;
        var completedSteps = steps.Where(s => s.Status == SagaStepStatus.Completed).ToList();

        _logger.LogInformation(
            "Starting compensation for saga {SagaId} with strategy {Strategy}, {Count} steps to compensate",
            saga.Id, strategy, completedSteps.Count);

        var candidates = strategy == CompensationStrategy.FromFailurePoint
            ? StepsBeforeFailurePoint(steps, completedSteps)
            : completedSteps;
        var ordered = OrderStepsForCompensation(candidates, strategy);

        if (strategy == CompensationStrategy.Manual)
        {
            return await RecordPendingManualCompensationsAsync(saga.Id, ordered, cancellationToken);
        }

        if (strategy == CompensationStrategy.Parallel)
        {
            return await CompensateParallelAsync(saga.Id, ordered, cancellationToken);
        }

        return await CompensateSequentialAsync(saga.Id, ordered, cancellationToken);
    }

    /// <summary>
    /// Determines the order in which steps should be compensated based on the chosen strategy.
    /// </summary>
    /// <param name="completedSteps">Steps that were completed and need rollback.</param>
    /// <param name="strategy">The compensation ordering strategy.</param>
    /// <returns>Ordered list of steps for compensation.</returns>
    public List<SagaStep> OrderStepsForCompensation(List<SagaStep> completedSteps, CompensationStrategy strategy)
    {
        return strategy switch
        {
            CompensationStrategy.ReverseOrder => completedSteps.OrderByDescending(s => s.Order).ToList(),
            CompensationStrategy.ForwardOrder => completedSteps.OrderBy(s => s.Order).ToList(),
            // CompensateAsync has already limited completedSteps to the steps before the failure point.
            CompensationStrategy.FromFailurePoint => completedSteps.OrderByDescending(s => s.Order).ToList(),
            CompensationStrategy.Parallel => completedSteps,
            // Listed last-in-first-out so the order matches how a person would undo the steps by hand.
            CompensationStrategy.Manual => completedSteps.OrderByDescending(s => s.Order).ToList(),
            _ => completedSteps.OrderByDescending(s => s.Order).ToList()
        };
    }

    /// <summary>
    /// Records a compensation transaction in the repository for audit purposes.
    /// </summary>
    /// <param name="sagaId">The saga being compensated.</param>
    /// <param name="step">The step being rolled back.</param>
    /// <param name="success">Whether the compensation succeeded.</param>
    /// <param name="errorMessage">Error details if compensation failed.</param>
    public async Task RecordCompensationAsync(string sagaId, SagaStep step, bool success, string? errorMessage = null)
    {
        var transaction = new CompensationTransaction
        {
            Id = Guid.NewGuid().ToString("N"),
            SagaId = sagaId,
            StepId = step.Id,
            Status = success ? CompensationStatus.Completed : CompensationStatus.Failed,
            InitiatedAt = DateTime.UtcNow,
            ErrorMessage = errorMessage
        };

        await _compensationRepository.CreateAsync(transaction);
        _logger.LogDebug("Compensation recorded for step {StepId}: success={Success}", step.Id, success);
    }

    /// <summary>
    /// Restricts completed steps to those ordered before the earliest Failed or TimedOut step.
    /// When no step has failed there is no failure point to bound against, so all completed steps are kept.
    /// </summary>
    private static List<SagaStep> StepsBeforeFailurePoint(List<SagaStep> steps, List<SagaStep> completedSteps)
    {
        var failurePointOrder = steps
            .Where(s => s.Status is SagaStepStatus.Failed or SagaStepStatus.TimedOut)
            .Select(s => (int?)s.Order)
            .Min();

        return failurePointOrder is { } order
            ? completedSteps.Where(s => s.Order < order).ToList()
            : completedSteps;
    }

    /// <summary>
    /// Leaves the steps untouched for a person to compensate: each one gets a Pending compensation transaction
    /// and stays Completed. Returns 0 because no automatic compensation failed.
    /// </summary>
    private async Task<int> RecordPendingManualCompensationsAsync(string sagaId, List<SagaStep> steps, CancellationToken ct)
    {
        foreach (var step in steps)
        {
            ct.ThrowIfCancellationRequested();
            await _compensationRepository.CreateAsync(new CompensationTransaction
            {
                SagaId = sagaId,
                StepId = step.Id,
                StepName = step.Name,
                Order = step.Order,
                CompensationUrl = step.CompensationUrl,
                Status = CompensationStatus.Pending,
                InitiatedAt = DateTime.UtcNow
            });
        }

        _logger.LogWarning(
            "Saga {SagaId} uses Manual compensation: {Count} step(s) left Completed and recorded as Pending",
            sagaId, steps.Count);
        return 0;
    }

    private async Task<int> CompensateSequentialAsync(string sagaId, List<SagaStep> steps, CancellationToken ct)
    {
        var failed = 0;
        foreach (var step in steps)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                step.Status = SagaStepStatus.Compensated;
                await _stepRepository.UpdateAsync(step);
                await RecordCompensationAsync(sagaId, step, true);
            }
            catch (Exception ex)
            {
                failed++;
                step.Status = SagaStepStatus.Completed;
                _logger.LogError(ex, "Compensation failed for step {StepId} in saga {SagaId}", step.Id, sagaId);
                await RecordCompensationAsync(sagaId, step, false, ex.Message);
            }
        }

        return failed;
    }

    private async Task<int> CompensateParallelAsync(string sagaId, List<SagaStep> steps, CancellationToken ct)
    {
        var tasks = steps.Select(async step =>
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                step.Status = SagaStepStatus.Compensated;
                await _stepRepository.UpdateAsync(step);
                await RecordCompensationAsync(sagaId, step, true);
                return true;
            }
            catch (Exception ex)
            {
                step.Status = SagaStepStatus.Completed;
                _logger.LogError(ex, "Parallel compensation failed for step {StepId}", step.Id);
                await RecordCompensationAsync(sagaId, step, false, ex.Message);
                return false;
            }
        });

        var succeeded = await Task.WhenAll(tasks);
        ct.ThrowIfCancellationRequested();
        return succeeded.Count(ok => !ok);
    }
}
