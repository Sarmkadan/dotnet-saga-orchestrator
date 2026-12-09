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
/// Integration tests for re-execution of saga steps: completed steps must not run again when a saga is
/// resumed under the same saga ID, retries must execute exactly once per attempt, and an external cancellation
/// must reach the in-flight step and compensate only the steps that completed.
/// </summary>
public class SagaStepReexecutionIntegrationTests
{
    /// <summary>
    /// Thrown by fake step actions to simulate a transient failure that a retry should recover from.
    /// </summary>
    private sealed class TransientStepException : Exception
    {
        public TransientStepException() : base("Simulated transient failure")
        {
        }
    }

    /// <summary>
    /// Step executor whose action fails a fixed number of times before succeeding, counting every attempt.
    /// </summary>
    private sealed class FlakyStepExecutor : StepExecutor
    {
        private readonly int _failuresBeforeSuccess;
        private int _attempts;

        public FlakyStepExecutor(ISagaStepRepository stepRepository, SagaOptions options, int failuresBeforeSuccess)
            : base(stepRepository, NullLogger<StepExecutor>.Instance, Options.Create(options))
        {
            _failuresBeforeSuccess = failuresBeforeSuccess;
        }

        /// <summary>
        /// Number of times the step action was invoked.
        /// </summary>
        public int Attempts => Volatile.Read(ref _attempts);

        protected override Task ExecuteStepActionAsync(SagaStep step, CancellationToken ct)
        {
            var attempt = Interlocked.Increment(ref _attempts);
            if (attempt <= _failuresBeforeSuccess)
                throw new TransientStepException();

            return Task.CompletedTask;
        }
    }

    /// <summary>
    /// Step executor whose action always fails, counting every attempt.
    /// </summary>
    private sealed class AlwaysFailingStepExecutor : StepExecutor
    {
        private int _attempts;

        public AlwaysFailingStepExecutor(ISagaStepRepository stepRepository, SagaOptions options)
            : base(stepRepository, NullLogger<StepExecutor>.Instance, Options.Create(options))
        {
        }

        /// <summary>
        /// Number of times the step action was invoked.
        /// </summary>
        public int Attempts => Volatile.Read(ref _attempts);

        protected override Task ExecuteStepActionAsync(SagaStep step, CancellationToken ct)
        {
            Interlocked.Increment(ref _attempts);
            throw new TransientStepException();
        }
    }

    /// <summary>
    /// Step repository decorator that counts how many times each step is started. The orchestrator persists a
    /// step in <see cref="SagaStepStatus.Executing"/> exactly once per execution, so that write is the count.
    /// </summary>
    private sealed class ExecutionCountingStepRepository : ISagaStepRepository
    {
        private readonly ISagaStepRepository _inner;
        private readonly ConcurrentDictionary<string, int> _executions = new();

        public ExecutionCountingStepRepository(ISagaStepRepository inner)
        {
            _inner = inner;
        }

        /// <summary>
        /// Returns how many times the step with the given name was started.
        /// </summary>
        public int ExecutionCount(string stepName) =>
            _executions.TryGetValue(stepName, out var count) ? count : 0;

        public Task<SagaStep?> GetByIdAsync(string id) => _inner.GetByIdAsync(id);

        public Task<SagaStep?> CreateAsync(SagaStep step) => _inner.CreateAsync(step);

        public async Task<SagaStep?> UpdateAsync(SagaStep step)
        {
            if (step.Status == SagaStepStatus.Executing)
                _executions.AddOrUpdate(step.Name, 1, (_, current) => current + 1);

            return await _inner.UpdateAsync(step);
        }

        public Task<bool> DeleteAsync(string id) => _inner.DeleteAsync(id);

        public Task<List<SagaStep>> GetBySagaIdAsync(string sagaId) => _inner.GetBySagaIdAsync(sagaId);

        public Task<List<SagaStep>> GetAllAsync() => _inner.GetAllAsync();

        public Task<SagaStep?> GetByOrderAsync(string sagaId, int order) => _inner.GetByOrderAsync(sagaId, order);

        public Task<List<SagaStep>> GetByStatusAsync(SagaStepStatus status) => _inner.GetByStatusAsync(status);
    }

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

        protected override Task ExecuteStepActionAsync(SagaStep step, CancellationToken ct) => _action(step, ct);
    }

    /// <summary>
    /// Wires a <see cref="SagaOrchestratorService"/> over in-memory repositories with a scripted step action.
    /// </summary>
    private sealed class CancellationHarness : IDisposable
    {
        public CancellationHarness(Func<SagaStep, CancellationToken, Task> stepAction)
        {
            var options = Options.Create(new SagaOptions());
            SagaRepository = new InMemorySagaRepository();
            StepRepository = new InMemorySagaStepRepository();
            CompensationRepository = new InMemoryCompensationTransactionRepository();
            var executor = new ScriptedStepExecutor(StepRepository, stepAction);

            Service = new SagaOrchestratorService(
                SagaRepository,
                StepRepository,
                executor,
                new CompensationHandler(CompensationRepository, StepRepository, NullLogger<CompensationHandler>.Instance, options),
                new TimeoutManager(NullLogger<TimeoutManager>.Instance, options),
                new SagaStore(SagaRepository, StepRepository, NullLogger<SagaStore>.Instance),
                NullLogger<SagaOrchestratorService>.Instance,
                options);
        }

        public InMemorySagaRepository SagaRepository { get; }
        public InMemorySagaStepRepository StepRepository { get; }
        public InMemoryCompensationTransactionRepository CompensationRepository { get; }
        public SagaOrchestratorService Service { get; }

        public void Dispose() => Service.Dispose();
    }

    private static SagaStepDefinition CreateStepDefinition(string name) =>
        new(name, "TestService", $"http://service/{name}", $"http://service/{name}/compensate");

    private static SagaDefinition CreateDefinition(params string[] stepNames)
    {
        var definition = new SagaDefinition("ReexecutionSaga", "Saga used for re-execution tests");
        foreach (var name in stepNames)
        {
            definition.AddStep(CreateStepDefinition(name));
        }
        return definition;
    }

    private static SagaOptions CreateOptions(int retries) => new()
    {
        RetryPolicies = new RetryPolicies
        {
            DefaultMaxRetries = retries,
            DefaultRetryDelayMs = 0
        }
    };

    private static async Task<SagaStep> CreateStepAsync(ISagaStepRepository stepRepository, string name)
    {
        var step = new SagaStep
        {
            SagaId = "saga-under-test",
            MaxRetries = 0,
            TimeoutSeconds = 30
        };
        step.Initialize(name, 1, $"http://service/{name}", $"http://service/{name}/compensate");
        await stepRepository.CreateAsync(step);
        return step;
    }

    /// <summary>
    /// Runs the saga under the same saga ID until the orchestrator reports nothing left to execute.
    /// The iteration cap turns a runaway loop into a test failure instead of a hang.
    /// </summary>
    private static async Task RunUntilNoStepRemainsAsync(SagaOrchestrationService service, string sagaId)
    {
        for (var i = 0; i < 20; i++)
        {
            var executed = await service.ExecuteNextStepAsync(sagaId);
            if (executed == null)
                return;
        }

        throw new InvalidOperationException("Saga did not finish within the iteration cap");
    }

    /// <summary>
    /// Running a saga again under the same saga ID after one step completed must not re-execute that step:
    /// each step runs exactly once across both runs, and a third run is a no-op.
    /// </summary>
    [Fact]
    public async Task ExecuteNextStepAsync_ResumedWithSameSagaId_DoesNotReexecuteCompletedSteps()
    {
        var sagaRepository = new InMemorySagaRepository();
        var stepRepository = new ExecutionCountingStepRepository(new InMemorySagaStepRepository());
        var compensationService = new CompensationService(
            new InMemoryCompensationTransactionRepository(), sagaRepository, stepRepository);
        var service = new SagaOrchestrationService(sagaRepository, stepRepository, compensationService);

        var saga = await service.CreateSagaAsync(CreateDefinition("Reserve", "Charge", "Ship"));
        await service.StartSagaAsync(saga.Id);

        // First run: only the first step executes before the run is interrupted.
        var firstRun = await service.ExecuteNextStepAsync(saga.Id);
        firstRun.Should().NotBeNull();
        firstRun!.Name.Should().Be("Reserve");
        stepRepository.ExecutionCount("Reserve").Should().Be(1);

        // Second run under the same saga ID drives the saga to completion.
        await RunUntilNoStepRemainsAsync(service, saga.Id);

        stepRepository.ExecutionCount("Reserve").Should().Be(1, "a completed step must not be re-executed");
        stepRepository.ExecutionCount("Charge").Should().Be(1);
        stepRepository.ExecutionCount("Ship").Should().Be(1);

        // Third run after completion: nothing is executed.
        var thirdRun = await service.ExecuteNextStepAsync(saga.Id);
        thirdRun.Should().BeNull();
        stepRepository.ExecutionCount("Reserve").Should().Be(1);
        stepRepository.ExecutionCount("Charge").Should().Be(1);
        stepRepository.ExecutionCount("Ship").Should().Be(1);

        var finalSaga = await service.GetSagaAsync(saga.Id);
        finalSaga.Status.Should().Be(SagaStatus.Completed);
        finalSaga.Steps.Should().OnlyContain(s => s.Status == SagaStepStatus.Completed);
    }

    /// <summary>
    /// A step that fails transiently N times and then succeeds is executed exactly N+1 times, where N is the
    /// configured retry count, and ends Completed.
    /// </summary>
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(3)]
    [InlineData(5)]
    public async Task ExecuteStepAsync_TransientFailuresThenSuccess_ExecutesRetryCountPlusOneTimes(int retries)
    {
        var stepRepository = new InMemorySagaStepRepository();
        var step = await CreateStepAsync(stepRepository, "Charge");
        var executor = new FlakyStepExecutor(stepRepository, CreateOptions(retries), failuresBeforeSuccess: retries);

        var succeeded = await executor.ExecuteStepAsync(step);

        succeeded.Should().BeTrue();
        executor.Attempts.Should().Be(retries + 1);
        step.Status.Should().Be(SagaStepStatus.Completed);
    }

    /// <summary>
    /// A step that keeps failing is executed exactly N+1 times, where N is the configured retry count, and then
    /// ends Failed without any further attempt.
    /// </summary>
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(3)]
    public async Task ExecuteStepAsync_PersistentFailure_ExecutesRetryCountPlusOneTimesThenFails(int retries)
    {
        var stepRepository = new InMemorySagaStepRepository();
        var step = await CreateStepAsync(stepRepository, "Charge");
        var executor = new AlwaysFailingStepExecutor(stepRepository, CreateOptions(retries));

        var succeeded = await executor.ExecuteStepAsync(step);

        succeeded.Should().BeFalse();
        executor.Attempts.Should().Be(retries + 1);
        step.Status.Should().Be(SagaStepStatus.Failed);
    }

    /// <summary>
    /// Cancelling the saga from outside while a step is in flight cancels the token that step received. The
    /// in-flight step is failed, the step that never started stays pending, and only the step that completed
    /// before the cancellation is compensated.
    /// </summary>
    [Fact]
    public async Task StartSagaAsync_ExternalCancelMidStep_CancelsStepTokenAndCompensatesCompletedStepsOnly()
    {
        using var cts = new CancellationTokenSource();
        var inFlightStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken inFlightToken = default;

        Task Action(SagaStep step, CancellationToken ct)
        {
            if (step.Name != "Second")
                return Task.CompletedTask;

            inFlightToken = ct;
            inFlightStarted.SetResult();
            return Task.Delay(Timeout.Infinite, ct);
        }

        using var harness = new CancellationHarness(Action);
        var running = harness.Service.StartSagaAsync(CreateDefinition("First", "Second", "Third"), "corr-token", cts.Token);

        await inFlightStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        cts.Cancel();
        var saga = await running.WaitAsync(TimeSpan.FromSeconds(10));

        inFlightToken.IsCancellationRequested.Should().BeTrue("the in-flight step must observe the external cancellation");
        saga.Status.Should().Be(SagaStatus.Cancelled);

        var steps = (await harness.StepRepository.GetBySagaIdAsync(saga.Id)).ToDictionary(s => s.Name);
        steps["First"].Status.Should().Be(SagaStepStatus.Compensated);
        steps["Second"].Status.Should().Be(SagaStepStatus.Failed);
        steps["Third"].Status.Should().Be(SagaStepStatus.Pending);

        var compensations = await harness.CompensationRepository.GetBySagaIdAsync(saga.Id);
        compensations.Select(c => c.StepId).Should().Equal(steps["First"].Id);
    }
}
