#nullable enable
// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

using System;
using System.Collections.Concurrent;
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
/// Central orchestrator that coordinates saga lifecycle: creation, step execution,
/// compensation on failure, and timeout enforcement across distributed transactions.
/// </summary>
public class SagaOrchestratorService : IDisposable
{
    private readonly ISagaRepository _sagaRepository;
    private readonly ISagaStepRepository _stepRepository;
    private readonly StepExecutor _stepExecutor;
    private readonly CompensationHandler _compensationHandler;
    private readonly TimeoutManager _timeoutManager;
    private readonly SagaStore _sagaStore;
    private readonly ILogger<SagaOrchestratorService> _logger;
    private readonly SagaOptions _options;
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _activeSagas = new();
    private readonly object _timeoutLock = new();
    private readonly HashSet<string> _timedOutSagas = new();
    private bool _disposed;

    /// <summary>
    /// Initializes a new instance of the <see cref="SagaOrchestratorService"/> class.
    /// </summary>
    public SagaOrchestratorService(
        ISagaRepository sagaRepository,
        ISagaStepRepository stepRepository,
        StepExecutor stepExecutor,
        CompensationHandler compensationHandler,
        TimeoutManager timeoutManager,
        SagaStore sagaStore,
        ILogger<SagaOrchestratorService> logger,
        IOptions<SagaOptions> options)
    {
        _sagaRepository = sagaRepository ?? throw new ArgumentNullException(nameof(sagaRepository));
        _stepRepository = stepRepository ?? throw new ArgumentNullException(nameof(stepRepository));
        _stepExecutor = stepExecutor ?? throw new ArgumentNullException(nameof(stepExecutor));
        _compensationHandler = compensationHandler ?? throw new ArgumentNullException(nameof(compensationHandler));
        _timeoutManager = timeoutManager ?? throw new ArgumentNullException(nameof(timeoutManager));
        _sagaStore = sagaStore ?? throw new ArgumentNullException(nameof(sagaStore));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _options = options?.Value ?? new SagaOptions();
        _timeoutManager.SetTimeoutCallback(OnSagaTimedOut);
    }

    /// <summary>
    /// Creates and starts a new saga from the given definition, executing steps sequentially.
    /// </summary>
    /// <remarks>
    /// When <paramref name="cancellationToken"/> is cancelled, no further step is scheduled, the step that is
    /// in flight (if any) is marked as failed, and the steps already completed are compensated using a token that
    /// is not linked to the caller's token (bounded by <c>CompensationTimeoutSeconds</c>). The saga finishes in
    /// <see cref="SagaStatus.Cancelled"/>. Cancelling through <see cref="AbortSagaAsync"/> keeps the
    /// <see cref="SagaStatus.Aborted"/> outcome and does not compensate. A saga still running after
    /// <c>DefaultSagaTimeoutSeconds</c> (capped at <c>MaxSagaTimeoutSeconds</c>) is cancelled the same way
    /// and finishes in <see cref="SagaStatus.TimedOut"/>.
    /// </remarks>
    /// <param name="definition">The saga definition describing steps and compensation strategy.</param>
    /// <param name="correlationId">Business correlation identifier for tracing.</param>
    /// <param name="cancellationToken">Token to cancel the saga execution.</param>
    /// <returns>The completed, compensated, cancelled or failed saga instance.</returns>
    public async Task<Saga> StartSagaAsync(
        SagaDefinition definition,
        string correlationId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(definition);
        ArgumentException.ThrowIfNullOrWhiteSpace(correlationId);

        var saga = new Saga
        {
            Id = Guid.NewGuid().ToString("N"),
            CorrelationId = correlationId,
            Status = SagaStatus.Initialized,
            Definition = definition,
            StartedAt = DateTime.UtcNow
        };

        await _sagaRepository.CreateAsync(saga);
        await CreateStepsAsync(saga);
        await _sagaStore.SaveSnapshotAsync(saga);
        _logger.LogInformation("Saga {SagaId} created with correlation {CorrelationId}", saga.Id, correlationId);

        var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _activeSagas.TryAdd(saga.Id, cts);

        try
        {
            var sagaTimeoutSeconds = Math.Min(
                _options.TimeoutPolicies.DefaultSagaTimeoutSeconds,
                _options.TimeoutPolicies.MaxSagaTimeoutSeconds);
            _timeoutManager.RegisterSaga(saga.Id, TimeSpan.FromSeconds(sagaTimeoutSeconds));
            saga.Status = SagaStatus.Running;
            await _sagaRepository.UpdateAsync(saga);

            var steps = await _stepRepository.GetBySagaIdAsync(saga.Id);
            foreach (var step in steps.OrderBy(s => s.Order))
            {
                // Checked before every step: once cancellation is requested, no new step is scheduled.
                cts.Token.ThrowIfCancellationRequested();

                var result = await _stepExecutor.ExecuteStepAsync(step, cts.Token);
                if (!result)
                {
                    _logger.LogWarning("Step {StepId} failed in saga {SagaId}, initiating compensation", step.Id, saga.Id);
                    saga.Status = SagaStatus.Compensating;
                    await _sagaRepository.UpdateAsync(saga);

                    using (var compensationCts = CreateCompensationTokenSource())
                    {
                        try
                        {
                            var failedCompensations = await _compensationHandler.CompensateAsync(saga, steps, compensationCts.Token);
                            if (failedCompensations > 0)
                            {
                                saga.Fail($"{failedCompensations} step compensation(s) failed");
                            }
                            else
                            {
                                saga.Status = SagaStatus.Compensated;
                            }
                        }
                        catch (OperationCanceledException) when (compensationCts.IsCancellationRequested)
                        {
                            _logger.LogError("Compensation of saga {SagaId} exceeded its timeout; some steps may remain uncompensated", saga.Id);
                            saga.Fail("Compensation exceeded its timeout");
                        }
                    }

                    await _sagaRepository.UpdateAsync(saga);
                    return saga;
                }
            }

            saga.Status = SagaStatus.Completed;
            saga.CompletedAt = DateTime.UtcNow;
            await _sagaRepository.UpdateAsync(saga);
            _logger.LogInformation("Saga {SagaId} completed successfully", saga.Id);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            await CompensateInterruptedSagaAsync(saga, SagaStatus.Cancelled, "Cancelled by request");
        }
        catch (OperationCanceledException) when (WasTimedOut(saga.Id))
        {
            await CompensateInterruptedSagaAsync(saga, SagaStatus.TimedOut, "Saga timeout exceeded");
        }
        catch (OperationCanceledException)
        {
            // Cancelled through AbortSagaAsync (not by the caller's token): keep the abort outcome.
            saga.Status = SagaStatus.Aborted;
            await _sagaRepository.UpdateAsync(saga);
            _logger.LogWarning("Saga {SagaId} was aborted", saga.Id);
        }
        finally
        {
            lock (_timeoutLock)
            {
                _activeSagas.TryRemove(saga.Id, out _);
                _timedOutSagas.Remove(saga.Id);
            }
            cts.Dispose();
            _timeoutManager.UnregisterSaga(saga.Id);
            await _sagaStore.SaveSnapshotAsync(saga);
        }

        return saga;
    }

    /// <summary>
    /// Retrieves the current state of a saga by its identifier.
    /// </summary>
    /// <param name="sagaId">The saga identifier.</param>
    /// <returns>The saga instance, or null if not found.</returns>
    public async Task<Saga?> GetSagaStatusAsync(string sagaId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sagaId);
        return await _sagaRepository.GetByIdAsync(sagaId);
    }

    /// <summary>
    /// Aborts a running saga and triggers compensation for completed steps.
    /// </summary>
    /// <param name="sagaId">The saga identifier to abort.</param>
    /// <returns>True if the saga was found and abort was initiated.</returns>
    public async Task<bool> AbortSagaAsync(string sagaId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sagaId);

        var saga = await _sagaRepository.GetByIdAsync(sagaId);
        if (saga == null || saga.Status is SagaStatus.Completed or SagaStatus.Compensated or SagaStatus.Aborted)
            return false;

        if (_activeSagas.TryGetValue(sagaId, out var cts))
        {
            await cts.CancelAsync();
        }

        saga.Status = SagaStatus.Aborted;
        await _sagaRepository.UpdateAsync(saga);
        _logger.LogInformation("Saga {SagaId} aborted by request", sagaId);
        return true;
    }

    /// <summary>
    /// Returns all sagas currently in a running or compensating state.
    /// </summary>
    /// <returns>List of active saga instances.</returns>
    public async Task<List<Saga>> GetActiveSagasAsync()
    {
        var running = await _sagaRepository.GetByStatusAsync(SagaStatus.Running);
        var compensating = await _sagaRepository.GetByStatusAsync(SagaStatus.Compensating);
        return running.Concat(compensating).ToList();
    }

    private async Task CreateStepsAsync(Saga saga)
    {
        foreach (var stepDef in saga.Definition.Steps.OrderBy(s => s.Order))
        {
            var step = new SagaStep
            {
                SagaId = saga.Id,
                MaxRetries = stepDef.MaxRetries,
                TimeoutSeconds = stepDef.TimeoutSeconds,
                RetryPolicy = stepDef.RetryPolicy
            };
            step.Initialize(stepDef.Name, stepDef.Order, stepDef.ServiceUrl, stepDef.CompensationUrl);

            await _stepRepository.CreateAsync(step);
        }
    }

    /// <summary>
    /// Marks an interrupted saga with the given terminal status and rolls back its completed steps. The in-flight
    /// step is failed, pending steps stay unexecuted, and the saga keeps <paramref name="status"/> as its final status.
    /// </summary>
    private async Task CompensateInterruptedSagaAsync(Saga saga, SagaStatus status, string reason)
    {
        saga.Status = status;
        saga.FailureReason = reason;
        saga.FailedAt = DateTime.UtcNow;
        await _sagaRepository.UpdateAsync(saga);
        _logger.LogWarning("Saga {SagaId} ended as {Status}; compensating completed steps", saga.Id, status);

        var steps = await _stepRepository.GetBySagaIdAsync(saga.Id);
        foreach (var step in steps.Where(s => s.Status is SagaStepStatus.Executing or SagaStepStatus.WaitingForRetry))
        {
            step.Fail("Step cancelled before completion");
            await _stepRepository.UpdateAsync(step);
        }

        using var compensationCts = CreateCompensationTokenSource();
        try
        {
            var failedCompensations = await _compensationHandler.CompensateAsync(saga, steps, compensationCts.Token);
            if (failedCompensations > 0)
            {
                _logger.LogWarning("Saga {SagaId} ended as {Status} with {FailedCount} failed compensation(s)", saga.Id, status, failedCompensations);
            }
        }
        catch (OperationCanceledException) when (compensationCts.IsCancellationRequested)
        {
            _logger.LogError("Compensation of cancelled saga {SagaId} exceeded its timeout; some steps may remain uncompensated", saga.Id);
        }
    }

    /// <summary>
    /// Invoked by <see cref="TimeoutManager"/> when a saga exceeds its timeout. Records the timeout and cancels the
    /// saga's execution token so the running <see cref="StartSagaAsync"/> compensates and finishes as TimedOut.
    /// Does nothing if the saga has already finished.
    /// </summary>
    private void OnSagaTimedOut(string sagaId)
    {
        CancellationTokenSource? cts;
        lock (_timeoutLock)
        {
            if (!_activeSagas.TryGetValue(sagaId, out cts))
                return;
            _timedOutSagas.Add(sagaId);
        }

        _logger.LogWarning("Saga {SagaId} exceeded its timeout; cancelling execution", sagaId);
        try
        {
            cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // The saga finished and disposed its token between the lookup and the cancel.
        }
    }

    private bool WasTimedOut(string sagaId)
    {
        lock (_timeoutLock)
        {
            return _timedOutSagas.Contains(sagaId);
        }
    }

    /// <summary>
    /// Creates a compensation token that is deliberately not linked to the caller's token, so a cancelled saga
    /// can still roll back. It is bounded by <c>CompensationTimeoutSeconds</c> so compensation cannot hang forever.
    /// </summary>
    private CancellationTokenSource CreateCompensationTokenSource()
    {
        var compensationCts = new CancellationTokenSource();
        compensationCts.CancelAfter(TimeSpan.FromSeconds(_options.TimeoutPolicies.CompensationTimeoutSeconds));
        return compensationCts;
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        foreach (var kvp in _activeSagas)
        {
            kvp.Value.Dispose();
        }
        _activeSagas.Clear();
        _timeoutManager.Dispose();
    }
}
