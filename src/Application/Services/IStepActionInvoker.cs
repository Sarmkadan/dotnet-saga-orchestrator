#nullable enable
// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

using System.Threading;
using System.Threading.Tasks;
using SagaOrchestrator.Core.Domain.Models;

namespace SagaOrchestrator.Application.Services;

/// <summary>
/// Performs the forward action of a saga step. <see cref="StepExecutor"/> calls this once per attempt,
/// wrapped in the step's timeout, and treats any exception as a failed attempt eligible for retry.
/// </summary>
public interface IStepActionInvoker
{
    /// <summary>
    /// Runs the forward action for one attempt of the step.
    /// </summary>
    /// <param name="step">The step being executed. <see cref="SagaStep.AttemptCount"/> already includes the current attempt.</param>
    /// <param name="ct">Cancelled when the attempt times out or the caller cancels the saga.</param>
    /// <returns>A task that completes when the action has succeeded.</returns>
    /// <exception cref="System.Exception">Any exception marks the attempt as failed. Throw to trigger a retry.</exception>
    Task InvokeAsync(SagaStep step, CancellationToken ct);
}
