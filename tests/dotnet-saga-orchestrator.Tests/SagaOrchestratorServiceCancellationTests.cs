#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SagaOrchestrator.Application.Services;
using SagaOrchestrator.Configuration;
using SagaOrchestrator.Core.Domain.Enums;
using SagaOrchestrator.Core.Domain.Models;
using SagaOrchestrator.Data;
using SagaOrchestrator.Data.Repositories;
using Xunit;

namespace SagaOrchestrator.Tests;

/// <summary>
/// Tests cancellation of <see cref="SagaOrchestratorService.StartSagaAsync"/>: cancellation before,
/// during, and after a step, and the compensation of completed steps that follows it.
/// </summary>
public class SagaOrchestratorServiceCancellationTests
{
    /// <summary>
    /// Step executor whose action is supplied by the test, so each step can be paused or cancelled on purpose.
    /// </summary>
    private sealed class ScriptedStepExecutor : StepExecutor
    {
        private readonly Func<SagaStep, CancellationToken, Task> _action;

        public ScriptedStepExecutor(ISagaStepRepository stepRepository, Func<SagaStep, CancellationToken, Task> action)
            : base(stepRepository, NullLogger<StepExecutor>.Instance, Options.Create(new SagaOptions()))
        {
            _action = action;
        }

        public List<string> ExecutedSteps { get; } = new();

        protected override Task ExecuteStepActionAsync(SagaStep step, CancellationToken ct)
        {
            ExecutedSteps.Add(step.Name);
            return _action(step, ct);
        }
    }

    /// <summary>
    /// Wires a <see cref="SagaOrchestratorService"/> over in-memory repositories.
    /// </summary>
    private sealed class Harness : IDisposable
    {
        public Harness(Func<SagaStep, CancellationToken, Task> stepAction, SagaOptions? sagaOptions = null)
        {
            var options = Options.Create(sagaOptions ?? new SagaOptions());
            SagaRepository = new InMemorySagaRepository();
            StepRepository = new InMemorySagaStepRepository();
            CompensationRepository = new InMemoryCompensationTransactionRepository();
            Executor = new ScriptedStepExecutor(StepRepository, stepAction);

            Service = new SagaOrchestratorService(
                SagaRepository,
                StepRepository,
                Executor,
                new CompensationHandler(CompensationRepository, StepRepository, NullLogger<CompensationHandler>.Instance, options),
                new TimeoutManager(NullLogger<TimeoutManager>.Instance, options),
                new SagaStore(SagaRepository, StepRepository, NullLogger<SagaStore>.Instance),
                NullLogger<SagaOrchestratorService>.Instance,
                options);
        }

        public InMemorySagaRepository SagaRepository { get; }
        public InMemorySagaStepRepository StepRepository { get; }
        public InMemoryCompensationTransactionRepository CompensationRepository { get; }
        public ScriptedStepExecutor Executor { get; }
        public SagaOrchestratorService Service { get; }

        public void Dispose() => Service.Dispose();
    }

    private static SagaDefinition CreateDefinition(params string[] stepNames)
    {
        var definition = new SagaDefinition("CancellationSaga", "Saga used for cancellation tests");
        foreach (var name in stepNames)
        {
            definition.AddStep(new SagaStepDefinition(name, "TestService", "http://service/action", "http://service/comp"));
        }
        return definition;
    }

    private static Task CompletedAction(SagaStep step, CancellationToken ct) => Task.CompletedTask;

    /// <summary>
    /// Cancelling before the saga starts: no step is scheduled and the saga ends as Cancelled.
    /// </summary>
    [Fact]
    public async Task StartSagaAsync_CancelledBeforeStart_DoesNotExecuteAnyStep()
    {
        using var harness = new Harness(CompletedAction);
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var saga = await harness.Service.StartSagaAsync(CreateDefinition("A", "B"), "corr-before", cts.Token);

        saga.Status.Should().Be(SagaStatus.Cancelled);
        harness.Executor.ExecutedSteps.Should().BeEmpty();
        var steps = await harness.StepRepository.GetBySagaIdAsync(saga.Id);
        steps.Should().OnlyContain(s => s.Status == SagaStepStatus.Pending);
        (await harness.CompensationRepository.GetBySagaIdAsync(saga.Id)).Should().BeEmpty();
    }

    /// <summary>
    /// Cancelling while the second step is running: the in-flight step is failed, the completed first step is
    /// compensated even though the caller's token is cancelled, the third step never starts, and the saga is Cancelled.
    /// </summary>
    [Fact]
    public async Task StartSagaAsync_CancelledDuringStep_CompensatesCompletedStepsAndMarksCancelled()
    {
        using var cts = new CancellationTokenSource();
        var secondStepStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        Task Action(SagaStep step, CancellationToken ct)
        {
            if (step.Name != "Second")
                return Task.CompletedTask;

            secondStepStarted.SetResult();
            return Task.Delay(Timeout.Infinite, ct);
        }

        using var harness = new Harness(Action);
        var running = harness.Service.StartSagaAsync(CreateDefinition("First", "Second", "Third"), "corr-during", cts.Token);

        await secondStepStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        cts.Cancel();
        var saga = await running.WaitAsync(TimeSpan.FromSeconds(10));

        saga.Status.Should().Be(SagaStatus.Cancelled);
        harness.Executor.ExecutedSteps.Should().Equal("First", "Second");

        var steps = (await harness.StepRepository.GetBySagaIdAsync(saga.Id)).ToDictionary(s => s.Name);
        steps["First"].Status.Should().Be(SagaStepStatus.Compensated);
        steps["Second"].Status.Should().Be(SagaStepStatus.Failed);
        steps["Third"].Status.Should().Be(SagaStepStatus.Pending);

        var compensations = await harness.CompensationRepository.GetBySagaIdAsync(saga.Id);
        compensations.Should().ContainSingle(c => c.StepId == steps["First"].Id && c.Status == CompensationStatus.Completed);
    }

    /// <summary>
    /// Cancelling right after the first step completes: the second step is never scheduled, the first step is
    /// compensated, and the saga is Cancelled.
    /// </summary>
    [Fact]
    public async Task StartSagaAsync_CancelledAfterStepCompletes_StopsSchedulingAndCompensates()
    {
        using var cts = new CancellationTokenSource();

        Task Action(SagaStep step, CancellationToken ct)
        {
            // Cancelling inside the first action means the executor still records it as Completed,
            // and the orchestrator then sees the token before scheduling the second step.
            if (step.Name == "First")
                cts.Cancel();
            return Task.CompletedTask;
        }

        using var harness = new Harness(Action);
        var saga = await harness.Service.StartSagaAsync(CreateDefinition("First", "Second"), "corr-after", cts.Token);

        saga.Status.Should().Be(SagaStatus.Cancelled);
        harness.Executor.ExecutedSteps.Should().Equal("First");

        var steps = (await harness.StepRepository.GetBySagaIdAsync(saga.Id)).ToDictionary(s => s.Name);
        steps["First"].Status.Should().Be(SagaStepStatus.Compensated);
        steps["Second"].Status.Should().Be(SagaStepStatus.Pending);
    }

    /// <summary>
    /// A saga that completes before cancellation is observed keeps its Completed status.
    /// </summary>
    [Fact]
    public async Task StartSagaAsync_NotCancelled_CompletesNormally()
    {
        using var harness = new Harness(CompletedAction);

        var saga = await harness.Service.StartSagaAsync(CreateDefinition("A", "B"), "corr-ok", CancellationToken.None);

        saga.Status.Should().Be(SagaStatus.Completed);
        harness.Executor.ExecutedSteps.Should().Equal("A", "B");
    }

    /// <summary>
    /// Aborting through the service (not the caller's token) keeps the Aborted outcome and does not compensate.
    /// </summary>
    [Fact]
    public async Task StartSagaAsync_AbortedDuringStep_KeepsAbortedAndSkipsCompensation()
    {
        var secondStepStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        Task Action(SagaStep step, CancellationToken ct)
        {
            if (step.Name != "Second")
                return Task.CompletedTask;

            secondStepStarted.SetResult();
            return Task.Delay(Timeout.Infinite, ct);
        }

        using var harness = new Harness(Action);
        var running = harness.Service.StartSagaAsync(CreateDefinition("First", "Second"), "corr-abort", CancellationToken.None);

        await secondStepStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var sagaId = (await harness.SagaRepository.GetAllAsync()).Single().Id;
        (await harness.Service.AbortSagaAsync(sagaId)).Should().BeTrue();

        var saga = await running.WaitAsync(TimeSpan.FromSeconds(10));

        saga.Status.Should().Be(SagaStatus.Aborted);
        var steps = (await harness.StepRepository.GetBySagaIdAsync(saga.Id)).ToDictionary(s => s.Name);
        steps["First"].Status.Should().Be(SagaStepStatus.Completed);
        (await harness.CompensationRepository.GetBySagaIdAsync(saga.Id)).Should().BeEmpty();
    }

    /// <summary>
    /// A saga still running after the saga-level timeout (1s) is cancelled: the in-flight step is failed, the
    /// completed first step is compensated, the third step never starts, and the saga ends as TimedOut.
    /// </summary>
    [Fact]
    public async Task StartSagaAsync_SagaTimeoutElapsed_CompensatesCompletedStepsAndMarksTimedOut()
    {
        var options = new SagaOptions();
        options.TimeoutPolicies.DefaultSagaTimeoutSeconds = 1;

        Task Action(SagaStep step, CancellationToken ct)
        {
            if (step.Name != "Second")
                return Task.CompletedTask;

            return Task.Delay(Timeout.Infinite, ct);
        }

        using var harness = new Harness(Action, options);
        var saga = await harness.Service
            .StartSagaAsync(CreateDefinition("First", "Second", "Third"), "corr-timeout", CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(10));

        saga.Status.Should().Be(SagaStatus.TimedOut);
        harness.Executor.ExecutedSteps.Should().Equal("First", "Second");

        var steps = (await harness.StepRepository.GetBySagaIdAsync(saga.Id)).ToDictionary(s => s.Name);
        steps["First"].Status.Should().Be(SagaStepStatus.Compensated);
        steps["Second"].Status.Should().Be(SagaStepStatus.Failed);
        steps["Third"].Status.Should().Be(SagaStepStatus.Pending);

        var compensations = await harness.CompensationRepository.GetBySagaIdAsync(saga.Id);
        compensations.Should().ContainSingle(c => c.StepId == steps["First"].Id && c.Status == CompensationStatus.Completed);
    }
}
