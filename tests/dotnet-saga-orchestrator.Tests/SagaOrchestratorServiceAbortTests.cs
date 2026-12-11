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
/// Tests <see cref="SagaOrchestratorService.AbortSagaAsync"/> and <see cref="SagaOrchestratorService.GetActiveSagasAsync"/>
/// directly, over in-memory repositories.
/// </summary>
public class SagaOrchestratorServiceAbortTests
{
    /// <summary>
    /// Step executor whose action is supplied by the test.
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
        public Harness(Func<SagaStep, CancellationToken, Task> stepAction)
        {
            var options = Options.Create(new SagaOptions());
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
        var definition = new SagaDefinition("AbortSaga", "Saga used for abort and active-listing tests");
        foreach (var name in stepNames)
        {
            definition.AddStep(new SagaStepDefinition(name, "TestService", "http://service/action", "http://service/comp"));
        }
        return definition;
    }

    private static Task CompletedAction(SagaStep step, CancellationToken ct) => Task.CompletedTask;

    private static Saga CreateSagaWithStatus(SagaStatus status)
    {
        return new Saga
        {
            CorrelationId = Guid.NewGuid().ToString("N"),
            Status = status,
            Definition = CreateDefinition("Only")
        };
    }

    /// <summary>
    /// Aborting an unknown identifier returns false and does not touch any saga.
    /// </summary>
    [Fact]
    public async Task AbortSagaAsync_UnknownId_ReturnsFalse()
    {
        using var harness = new Harness(CompletedAction);

        var result = await harness.Service.AbortSagaAsync("does-not-exist");

        result.Should().BeFalse();
        (await harness.SagaRepository.GetAllAsync()).Should().BeEmpty();
    }

    /// <summary>
    /// A saga that already finished as Completed cannot be aborted, and its status is left unchanged.
    /// </summary>
    [Fact]
    public async Task AbortSagaAsync_CompletedSaga_ReturnsFalseAndKeepsStatus()
    {
        using var harness = new Harness(CompletedAction);
        var saga = await harness.Service.StartSagaAsync(CreateDefinition("A", "B"), "corr-completed");

        var result = await harness.Service.AbortSagaAsync(saga.Id);

        result.Should().BeFalse();
        (await harness.Service.GetSagaStatusAsync(saga.Id))!.Status.Should().Be(SagaStatus.Completed);
    }

    /// <summary>
    /// Sagas in a terminal state (Compensated, Aborted) cannot be aborted again. Seeded directly into the repository
    /// because the Compensated outcome is only a status here; the abort check reads nothing else.
    /// </summary>
    [Theory]
    [InlineData(SagaStatus.Compensated)]
    [InlineData(SagaStatus.Aborted)]
    public async Task AbortSagaAsync_TerminalSaga_ReturnsFalseAndKeepsStatus(SagaStatus terminalStatus)
    {
        using var harness = new Harness(CompletedAction);
        var saga = CreateSagaWithStatus(terminalStatus);
        await harness.SagaRepository.CreateAsync(saga);

        var result = await harness.Service.AbortSagaAsync(saga.Id);

        result.Should().BeFalse();
        (await harness.Service.GetSagaStatusAsync(saga.Id))!.Status.Should().Be(terminalStatus);
    }

    /// <summary>
    /// Aborting a saga that was already aborted by a previous call returns false the second time.
    /// </summary>
    [Fact]
    public async Task AbortSagaAsync_AlreadyAbortedRunningSaga_ReturnsFalseOnSecondCall()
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
        var running = harness.Service.StartSagaAsync(CreateDefinition("First", "Second"), "corr-double-abort", CancellationToken.None);

        await secondStepStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var sagaId = (await harness.SagaRepository.GetAllAsync()).Single().Id;

        (await harness.Service.AbortSagaAsync(sagaId)).Should().BeTrue();
        (await harness.Service.AbortSagaAsync(sagaId)).Should().BeFalse();

        await running.WaitAsync(TimeSpan.FromSeconds(10));
    }

    /// <summary>
    /// Aborting a running saga cancels its in-flight step: StartSagaAsync returns Aborted, the persisted status matches,
    /// and no step after the blocked one is executed.
    /// </summary>
    [Fact]
    public async Task AbortSagaAsync_RunningSaga_StartSagaReturnsAbortedAndStopsExecution()
    {
        var secondStepStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondStepGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        Task Action(SagaStep step, CancellationToken ct)
        {
            if (step.Name != "Second")
                return Task.CompletedTask;

            secondStepStarted.SetResult();
            return secondStepGate.Task.WaitAsync(ct);
        }

        using var harness = new Harness(Action);
        var running = harness.Service.StartSagaAsync(CreateDefinition("First", "Second", "Third"), "corr-abort-running", CancellationToken.None);

        await secondStepStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var sagaId = (await harness.SagaRepository.GetAllAsync()).Single().Id;

        (await harness.Service.AbortSagaAsync(sagaId)).Should().BeTrue();

        var returned = await running.WaitAsync(TimeSpan.FromSeconds(10));

        returned.Status.Should().Be(SagaStatus.Aborted);
        (await harness.Service.GetSagaStatusAsync(sagaId))!.Status.Should().Be(SagaStatus.Aborted);
        harness.Executor.ExecutedSteps.Should().Equal("First", "Second");
        var steps = (await harness.StepRepository.GetBySagaIdAsync(sagaId)).ToDictionary(s => s.Name);
        steps["Third"].Status.Should().Be(SagaStepStatus.Pending);
    }

    /// <summary>
    /// GetActiveSagasAsync returns sagas in Running and Compensating and excludes every terminal status.
    /// </summary>
    [Fact]
    public async Task GetActiveSagasAsync_ReturnsRunningAndCompensatingOnly()
    {
        using var harness = new Harness(CompletedAction);
        var running = CreateSagaWithStatus(SagaStatus.Running);
        var compensating = CreateSagaWithStatus(SagaStatus.Compensating);
        await harness.SagaRepository.CreateAsync(running);
        await harness.SagaRepository.CreateAsync(compensating);

        var terminalStatuses = new[]
        {
            SagaStatus.Completed, SagaStatus.Failed, SagaStatus.Compensated,
            SagaStatus.Aborted, SagaStatus.Cancelled, SagaStatus.TimedOut
        };
        foreach (var status in terminalStatuses)
        {
            await harness.SagaRepository.CreateAsync(CreateSagaWithStatus(status));
        }

        var active = await harness.Service.GetActiveSagasAsync();

        active.Select(s => s.Id).Should().BeEquivalentTo(new[] { running.Id, compensating.Id });
        active.Should().OnlyContain(s => s.Status == SagaStatus.Running || s.Status == SagaStatus.Compensating);
    }

    /// <summary>
    /// GetActiveSagasAsync lists a saga that is blocked mid-step as Running, and drops it once it is aborted.
    /// </summary>
    [Fact]
    public async Task GetActiveSagasAsync_BlockedSaga_ListedWhileRunningAndDroppedAfterAbort()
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
        var running = harness.Service.StartSagaAsync(CreateDefinition("First", "Second"), "corr-active", CancellationToken.None);

        await secondStepStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var sagaId = (await harness.SagaRepository.GetAllAsync()).Single().Id;

        (await harness.Service.GetActiveSagasAsync()).Select(s => s.Id).Should().Equal(sagaId);

        (await harness.Service.AbortSagaAsync(sagaId)).Should().BeTrue();
        await running.WaitAsync(TimeSpan.FromSeconds(10));

        (await harness.Service.GetActiveSagasAsync()).Should().BeEmpty();
    }

    /// <summary>
    /// Documents a race: AbortSagaAsync is invoked from inside the last step, so it runs while the orchestrator is
    /// still finishing. The abort reports success and persists Aborted, but the orchestrator then writes Completed
    /// over it. Expected: an accepted abort ends as Aborted and matches the value returned by StartSagaAsync.
    /// </summary>
    [Fact(Skip = "Known race: AbortSagaAsync (called during the last step) returns true and writes Aborted, but the " +
                 "orchestrator's final UpdateAsync overwrites it with Completed, so the abort is silently lost. " +
                 "Left unfixed here; production code is not changed by this test.")]
    public async Task AbortSagaAsync_DuringLastStep_PersistedStatusMatchesStartSagaResult()
    {
        Harness? harness = null;
        bool? abortAccepted = null;

        async Task Action(SagaStep step, CancellationToken ct)
        {
            if (step.Name != "Last")
                return;

            var sagaId = (await harness!.SagaRepository.GetAllAsync()).Single().Id;
            abortAccepted = await harness.Service.AbortSagaAsync(sagaId);
        }

        harness = new Harness(Action);
        using (harness)
        {
            var returned = await harness.Service.StartSagaAsync(CreateDefinition("First", "Last"), "corr-race", CancellationToken.None);

            var persisted = await harness.Service.GetSagaStatusAsync(returned.Id);
            persisted!.Status.Should().Be(returned.Status, "the persisted status must match what StartSagaAsync returned");

            abortAccepted.Should().BeTrue();
            returned.Status.Should().Be(SagaStatus.Aborted, "an accepted abort must not be overwritten by Completed");
        }
    }
}
