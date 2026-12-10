#nullable enable
// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

using System;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SagaOrchestrator.Application.Services;
using SagaOrchestrator.Configuration;
using SagaOrchestrator.Core.Domain.Enums;
using SagaOrchestrator.Core.Domain.Models;
using SagaOrchestrator.Data.Repositories;
using Xunit;

namespace SagaOrchestrator.Tests;

/// <summary>
/// Tests for per-step retry and timeout settings in <see cref="StepExecutor"/>: the step's own
/// <see cref="SagaStep.MaxRetries"/> and <see cref="SagaStep.TimeoutSeconds"/> take precedence over the
/// configured defaults, timeouts are clamped to the configured maximum, and caller cancellation is never retried.
/// </summary>
public class StepExecutorTests
{
    /// <summary>
    /// Step executor whose action is supplied by the test and which counts every attempt.
    /// </summary>
    private sealed class ScriptedStepExecutor : StepExecutor
    {
        private readonly Func<int, SagaStep, CancellationToken, Task> _action;
        private int _attempts;

        public ScriptedStepExecutor(ISagaStepRepository stepRepository, SagaOptions options, Func<int, SagaStep, CancellationToken, Task> action)
            : base(stepRepository, NullLogger<StepExecutor>.Instance, Options.Create(options))
        {
            _action = action;
        }

        /// <summary>
        /// Number of times the step action was invoked, including the failing and timed-out attempts.
        /// </summary>
        public int Attempts => Volatile.Read(ref _attempts);

        protected override Task ExecuteStepActionAsync(SagaStep step, CancellationToken ct)
        {
            var attempt = Interlocked.Increment(ref _attempts);
            return _action(attempt, step, ct);
        }
    }

    /// <summary>
    /// Action that fails with an exception on every attempt.
    /// </summary>
    private static Task AlwaysThrow(int attempt, SagaStep step, CancellationToken ct) =>
        throw new InvalidOperationException("Simulated step failure");

    /// <summary>
    /// Action that never completes on its own and only ends when the attempt's token is cancelled.
    /// </summary>
    private static Task WaitForCancellation(int attempt, SagaStep step, CancellationToken ct) =>
        Task.Delay(Timeout.Infinite, ct);

    /// <summary>
    /// Options with tiny backoff so retries finish quickly. The default retry count is deliberately different from
    /// the step values used in the tests, so a test that passes proves the step's own setting was used.
    /// </summary>
    private static SagaOptions CreateOptions(int defaultMaxRetries = 7, int defaultTimeoutSeconds = 3600) => new()
    {
        RetryPolicies = new RetryPolicies
        {
            DefaultMaxRetries = defaultMaxRetries,
            DefaultRetryDelayMs = 1,
            MaxBackoffDelayMs = 5
        },
        TimeoutPolicies = new TimeoutPolicies
        {
            DefaultStepTimeoutSeconds = defaultTimeoutSeconds,
            MaxStepTimeoutSeconds = 3600
        }
    };

    private static async Task<SagaStep> CreateStepAsync(ISagaStepRepository stepRepository, int maxRetries, int timeoutSeconds)
    {
        var step = new SagaStep
        {
            SagaId = "saga-under-test",
            MaxRetries = maxRetries,
            TimeoutSeconds = timeoutSeconds
        };
        step.Initialize("Charge", 1, "http://service/charge", "http://service/charge/compensate");
        await stepRepository.CreateAsync(step);
        return step;
    }

    /// <summary>
    /// A step whose action always throws is attempted exactly <see cref="SagaStep.MaxRetries"/> + 1 times, ignoring
    /// the larger default from options, and ends Failed with the exception message recorded.
    /// </summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task ExecuteStepAsync_ActionAlwaysThrows_UsesStepMaxRetriesAndEndsFailed(int maxRetries)
    {
        var stepRepository = new InMemorySagaStepRepository();
        var step = await CreateStepAsync(stepRepository, maxRetries, timeoutSeconds: 30);
        var executor = new ScriptedStepExecutor(stepRepository, CreateOptions(), AlwaysThrow);

        var succeeded = await executor.ExecuteStepAsync(step);

        succeeded.Should().BeFalse();
        executor.Attempts.Should().Be(maxRetries + 1);
        step.Status.Should().Be(SagaStepStatus.Failed);
        step.ErrorMessage.Should().Be("Simulated step failure");
    }

    /// <summary>
    /// A step with <see cref="SagaStep.MaxRetries"/> of zero falls back to the configured default retry count.
    /// </summary>
    [Fact]
    public async Task ExecuteStepAsync_StepMaxRetriesIsZero_FallsBackToOptionsDefault()
    {
        var stepRepository = new InMemorySagaStepRepository();
        var step = await CreateStepAsync(stepRepository, maxRetries: 0, timeoutSeconds: 30);
        var executor = new ScriptedStepExecutor(stepRepository, CreateOptions(defaultMaxRetries: 2), AlwaysThrow);

        var succeeded = await executor.ExecuteStepAsync(step);

        succeeded.Should().BeFalse();
        executor.Attempts.Should().Be(3);
        step.Status.Should().Be(SagaStepStatus.Failed);
    }

    /// <summary>
    /// A step that fails a few times and then succeeds completes on the attempt after its last failure.
    /// </summary>
    [Fact]
    public async Task ExecuteStepAsync_FailsTwiceThenSucceeds_CompletesWithinStepMaxRetries()
    {
        var stepRepository = new InMemorySagaStepRepository();
        var step = await CreateStepAsync(stepRepository, maxRetries: 3, timeoutSeconds: 30);
        var executor = new ScriptedStepExecutor(stepRepository, CreateOptions(), (attempt, _, _) =>
            attempt <= 2 ? throw new InvalidOperationException("transient") : Task.CompletedTask);

        var succeeded = await executor.ExecuteStepAsync(step);

        succeeded.Should().BeTrue();
        executor.Attempts.Should().Be(3);
        step.Status.Should().Be(SagaStepStatus.Completed);
    }

    /// <summary>
    /// An action that exceeds the step's timeout is attempted exactly <see cref="SagaStep.MaxRetries"/> + 1 times and
    /// ends TimedOut, with an error message recorded on the final attempt. The step's <see cref="SagaStep.TimeoutSeconds"/>
    /// of 3600 is clamped to <see cref="TimeoutPolicies.MaxStepTimeoutSeconds"/> of 1, so each attempt takes about one second.
    /// </summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task ExecuteStepAsync_ActionExceedsTimeout_UsesStepMaxRetriesAndEndsTimedOut(int maxRetries)
    {
        var options = CreateOptions();
        options.TimeoutPolicies.MaxStepTimeoutSeconds = 1;
        var stepRepository = new InMemorySagaStepRepository();
        var step = await CreateStepAsync(stepRepository, maxRetries, timeoutSeconds: 3600);
        var executor = new ScriptedStepExecutor(stepRepository, options, WaitForCancellation);

        var succeeded = await executor.ExecuteStepAsync(step);

        succeeded.Should().BeFalse();
        executor.Attempts.Should().Be(maxRetries + 1);
        step.Status.Should().Be(SagaStepStatus.TimedOut);
        step.ErrorMessage.Should().Contain("timed out after 1 seconds");
    }

    /// <summary>
    /// Cancelling the caller's token while the action is running propagates <see cref="OperationCanceledException"/>
    /// immediately: the action is attempted once, is not retried, and the step is not marked Failed or TimedOut.
    /// </summary>
    [Fact]
    public async Task ExecuteStepAsync_CallerCancelsDuringAction_PropagatesWithoutRetry()
    {
        using var cts = new CancellationTokenSource();
        var stepRepository = new InMemorySagaStepRepository();
        var step = await CreateStepAsync(stepRepository, maxRetries: 3, timeoutSeconds: 30);
        var executor = new ScriptedStepExecutor(stepRepository, CreateOptions(), (_, _, ct) =>
        {
            cts.Cancel();
            return Task.Delay(Timeout.Infinite, ct);
        });

        Func<Task> act = () => executor.ExecuteStepAsync(step, cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        executor.Attempts.Should().Be(1);
        step.Status.Should().Be(SagaStepStatus.Executing);
    }

    /// <summary>
    /// Cancelling the caller's token during the backoff delay after a timed-out attempt propagates
    /// <see cref="OperationCanceledException"/> and does not start another attempt.
    /// </summary>
    [Fact]
    public async Task ExecuteStepAsync_CallerCancelsDuringTimeoutBackoff_PropagatesWithoutRetry()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        var options = CreateOptions();
        options.RetryPolicies.DefaultRetryDelayMs = 60_000;
        options.RetryPolicies.MaxBackoffDelayMs = 60_000;
        var stepRepository = new InMemorySagaStepRepository();
        var step = await CreateStepAsync(stepRepository, maxRetries: 3, timeoutSeconds: 1);
        var executor = new ScriptedStepExecutor(stepRepository, options, WaitForCancellation);

        Func<Task> act = () => executor.ExecuteStepAsync(step, cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        executor.Attempts.Should().Be(1);
        step.Status.Should().Be(SagaStepStatus.TimedOut);
    }
}
