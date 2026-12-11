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
/// Default <see cref="IStepActionInvoker"/> used by <see cref="StepExecutor"/> when none is supplied.
/// Does nothing and always succeeds, so steps complete without contacting their <see cref="SagaStep.ServiceUrl"/>.
/// </summary>
public sealed class NoOpStepActionInvoker : IStepActionInvoker
{
    /// <summary>
    /// Returns a completed task without performing any work.
    /// </summary>
    public Task InvokeAsync(SagaStep step, CancellationToken ct) => Task.CompletedTask;
}
