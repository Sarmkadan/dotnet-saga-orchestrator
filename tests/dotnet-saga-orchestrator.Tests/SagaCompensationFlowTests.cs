#nullable enable

using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using SagaOrchestrator.Application.Services;
using SagaOrchestrator.Configuration;
using SagaOrchestrator.Core.Domain.Enums;
using SagaOrchestrator.Core.Domain.Models;
using SagaOrchestrator.Data;
using SagaOrchestrator.Data.Repositories;
using Xunit;

namespace SagaOrchestrator.Tests;

/// <summary>
/// Integration tests that drive a full multi-step saga, force a mid-transaction failure,
/// and assert that compensating transactions are executed in the correct order.
/// These exercise the orchestrator, the compensation service, and the in-memory repositories
/// wired together exactly as <see cref="ServiceConfiguration.AddSagaOrchestrator(IServiceCollection)"/>
/// registers them.
/// </summary>
public class SagaCompensationFlowTests
{
    private static IServiceProvider CreateProvider()
    {
        var services = new ServiceCollection();
        services.AddSagaOrchestrator();
        return services.BuildServiceProvider();
    }

    private static async Task<SagaDefinition> BuildThreeStepDefinitionAsync(
        SagaDefinitionService definitions,
        CompensationStrategy strategy = CompensationStrategy.ReverseOrder)
    {
        var definition = await definitions.CreateDefinitionAsync(
            "OrderProcessing", "Charge, reserve, then ship an order");

        await definitions.AddStepAsync(definition.Id, new SagaStepDefinition(
            "ProcessPayment", "payment-service",
            "http://payment/charge", "http://payment/refund"));

        await definitions.AddStepAsync(definition.Id, new SagaStepDefinition(
            "ReserveInventory", "inventory-service",
            "http://inventory/reserve", "http://inventory/release"));

        await definitions.AddStepAsync(definition.Id, new SagaStepDefinition(
            "ScheduleShipping", "shipping-service",
            "http://shipping/schedule", "http://shipping/cancel"));

        var stored = await definitions.GetDefinitionAsync(definition.Id);
        stored!.CompensationStrategy = strategy;
        return stored;
    }

    /// <summary>
    /// Drives a three-step saga so the first two steps complete, then forces the saga to fail
    /// as if the third step blew up mid-transaction. Asserts that compensations run in strict
    /// reverse order of completion and that the saga ends in the Compensated state.
    /// </summary>
    [Fact]
    public async Task ForcedMidTransactionFailure_CompensationsRunInReverseOrder()
    {
        var provider = CreateProvider();
        var definitions = provider.GetRequiredService<SagaDefinitionService>();
        var orchestrator = provider.GetRequiredService<SagaOrchestrationService>();
        var compensation = provider.GetRequiredService<CompensationService>();

        var definition = await BuildThreeStepDefinitionAsync(definitions);

        var saga = await orchestrator.CreateSagaAsync(definition, maxRetries: 0, timeoutSeconds: 120);
        await orchestrator.StartSagaAsync(saga.Id);

        // Complete the first two steps normally.
        await orchestrator.ExecuteNextStepAsync(saga.Id); // ProcessPayment
        await orchestrator.ExecuteNextStepAsync(saga.Id); // ReserveInventory

        var running = await orchestrator.GetSagaAsync(saga.Id);
        running.Steps.Count(s => s.Status == SagaStepStatus.Completed).Should().Be(2);

        // Force the mid-transaction failure: the third step (shipping) fails and the saga fails.
        running.Fail("shipping-service rejected the shipment mid-transaction");
        await provider.GetRequiredService<ISagaRepository>().UpdateAsync(running);

        // Begin compensation, then pull compensations one at a time recording their execution order.
        await compensation.BeginCompensationAsync(running);

        var executionOrder = new List<int>();
        var executedNames = new List<string>();
        CompensationTransaction? next;
        while ((next = await compensation.ExecuteNextCompensationAsync(saga.Id)) != null)
        {
            executionOrder.Add(next.Order);
            executedNames.Add(next.StepName);
        }

        // Only the two completed steps are compensated, newest first (reverse order).
        executionOrder.Should().Equal(2, 1);
        executedNames.Should().Equal("ReserveInventory", "ProcessPayment");

        var final = await orchestrator.GetSagaAsync(saga.Id);
        final.Status.Should().Be(SagaStatus.Compensated);
        final.Steps.Where(s => s.CompensatedAt != null)
            .Should().OnlyContain(s => s.Status == SagaStepStatus.Compensated);
    }

    /// <summary>
    /// The orchestrator's own <see cref="SagaOrchestrationService.CompensateSagaAsync(string)"/> should
    /// drive every pending compensation to completion in one call and leave the saga Compensated.
    /// </summary>
    [Fact]
    public async Task CompensateSagaAsync_DrivesAllCompensationsToCompletion()
    {
        var provider = CreateProvider();
        var definitions = provider.GetRequiredService<SagaDefinitionService>();
        var orchestrator = provider.GetRequiredService<SagaOrchestrationService>();
        var sagaRepo = provider.GetRequiredService<ISagaRepository>();

        var definition = await BuildThreeStepDefinitionAsync(definitions);

        var saga = await orchestrator.CreateSagaAsync(definition, maxRetries: 0, timeoutSeconds: 120);
        await orchestrator.StartSagaAsync(saga.Id);
        await orchestrator.ExecuteNextStepAsync(saga.Id);
        await orchestrator.ExecuteNextStepAsync(saga.Id);
        await orchestrator.ExecuteNextStepAsync(saga.Id); // all three complete

        var completed = await orchestrator.GetSagaAsync(saga.Id);
        completed.Status.Should().Be(SagaStatus.Completed);

        // Now force a failure post-hoc and let the orchestrator unwind everything.
        completed.Fail("downstream reconciliation detected an inconsistency");
        await sagaRepo.UpdateAsync(completed);

        var result = await orchestrator.CompensateSagaAsync(saga.Id);

        result.Status.Should().Be(SagaStatus.Compensated);
        var comps = await provider.GetRequiredService<CompensationService>().GetCompensationsAsync(saga.Id);
        comps.Should().HaveCount(3);
        comps.Should().OnlyContain(c => c.Status == CompensationStatus.Completed);
    }

    /// <summary>
    /// With the ForwardOrder strategy the same failed saga compensates oldest step first,
    /// which is the mirror image of the reverse-order default.
    /// </summary>
    [Fact]
    public async Task ForwardOrderStrategy_CompensatesOldestStepFirst()
    {
        var provider = CreateProvider();
        var definitions = provider.GetRequiredService<SagaDefinitionService>();
        var orchestrator = provider.GetRequiredService<SagaOrchestrationService>();
        var compensation = provider.GetRequiredService<CompensationService>();

        var definition = await BuildThreeStepDefinitionAsync(definitions, CompensationStrategy.ForwardOrder);

        var saga = await orchestrator.CreateSagaAsync(definition, maxRetries: 0, timeoutSeconds: 120);
        await orchestrator.StartSagaAsync(saga.Id);
        await orchestrator.ExecuteNextStepAsync(saga.Id);
        await orchestrator.ExecuteNextStepAsync(saga.Id);

        var running = await orchestrator.GetSagaAsync(saga.Id);
        running.Fail("forced failure to exercise the forward compensation strategy");
        await provider.GetRequiredService<ISagaRepository>().UpdateAsync(running);

        await compensation.BeginCompensationAsync(running);

        var executionOrder = new List<int>();
        CompensationTransaction? next;
        while ((next = await compensation.ExecuteNextCompensationAsync(saga.Id)) != null)
        {
            executionOrder.Add(next.Order);
        }

        executionOrder.Should().Equal(1, 2);
    }

    /// <summary>
    /// Step executor whose action is supplied by the test, so a step can be made to fail on purpose.
    /// </summary>
    private sealed class ScriptedStepExecutor : StepExecutor
    {
        private readonly Func<SagaStep, CancellationToken, Task> _action;

        public ScriptedStepExecutor(ISagaStepRepository stepRepository, Func<SagaStep, CancellationToken, Task> action)
            : base(stepRepository, Microsoft.Extensions.Logging.Abstractions.NullLogger<StepExecutor>.Instance,
                Microsoft.Extensions.Options.Options.Create(new SagaOptions()))
        {
            _action = action;
        }

        protected override Task ExecuteStepActionAsync(SagaStep step, CancellationToken ct) => _action(step, ct);
    }

    /// <summary>
    /// In-memory step repository whose update fails for any step being marked Compensated, simulating a
    /// store outage during rollback. All other operations are delegated to an in-memory repository.
    /// </summary>
    private sealed class CompensationUpdateFailingStepRepository : ISagaStepRepository
    {
        private readonly InMemorySagaStepRepository _inner = new();

        public Task<SagaStep?> GetByIdAsync(string id) => _inner.GetByIdAsync(id);
        public Task<SagaStep?> CreateAsync(SagaStep step) => _inner.CreateAsync(step);
        public Task<bool> DeleteAsync(string id) => _inner.DeleteAsync(id);
        public Task<List<SagaStep>> GetBySagaIdAsync(string sagaId) => _inner.GetBySagaIdAsync(sagaId);
        public Task<List<SagaStep>> GetAllAsync() => _inner.GetAllAsync();
        public Task<SagaStep?> GetByOrderAsync(string sagaId, int order) => _inner.GetByOrderAsync(sagaId, order);
        public Task<List<SagaStep>> GetByStatusAsync(SagaStepStatus status) => _inner.GetByStatusAsync(status);

        public Task<SagaStep?> UpdateAsync(SagaStep step)
        {
            if (step.Status == SagaStepStatus.Compensated)
                return Task.FromException<SagaStep?>(new InvalidOperationException("step store unavailable"));

            return _inner.UpdateAsync(step);
        }
    }

    /// <summary>
    /// A cancelled token with the Parallel strategy must surface as OperationCanceledException before any
    /// compensation runs: no step is marked Compensated and no compensation transaction is recorded.
    /// </summary>
    [Fact]
    public async Task ParallelStrategy_CancelledToken_ThrowsAndLeavesStepsUncompensated()
    {
        var stepRepository = new InMemorySagaStepRepository();
        var compensationRepository = new InMemoryCompensationTransactionRepository();
        var handler = new CompensationHandler(
            compensationRepository,
            stepRepository,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<CompensationHandler>.Instance,
            Microsoft.Extensions.Options.Options.Create(new SagaOptions()));

        var definition = new SagaDefinition("ParallelCompensation", "Parallel compensation test")
        {
            CompensationStrategy = CompensationStrategy.Parallel
        };
        var saga = new Saga { Id = "saga-parallel-cancelled", Definition = definition };

        var steps = new List<SagaStep>();
        foreach (var (name, order) in new[] { ("First", 1), ("Second", 2) })
        {
            var step = new SagaStep { SagaId = saga.Id };
            step.Initialize(name, order, "http://service/action", "http://service/comp");
            step.Complete();
            await stepRepository.CreateAsync(step);
            steps.Add(step);
        }

        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var act = () => handler.CompensateAsync(saga, steps, cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        steps.Should().OnlyContain(s => s.Status == SagaStepStatus.Completed);
        (await compensationRepository.GetBySagaIdAsync(saga.Id)).Should().BeEmpty();
    }

    /// <summary>
    /// When rolling back a completed step fails in the step store, the saga must not end as Compensated:
    /// it ends as Failed with the number of failed compensations as its failure reason.
    /// </summary>
    [Fact]
    public async Task StartSagaAsync_CompensationStepUpdateFails_EndsFailedNotCompensated()
    {
        var sagaRepository = new InMemorySagaRepository();
        var stepRepository = new CompensationUpdateFailingStepRepository();
        var compensationRepository = new InMemoryCompensationTransactionRepository();
        var options = Microsoft.Extensions.Options.Options.Create(new SagaOptions());
        var logger = Microsoft.Extensions.Logging.Abstractions.NullLogger<SagaOrchestratorService>.Instance;

        using var service = new SagaOrchestratorService(
            sagaRepository,
            stepRepository,
            new ScriptedStepExecutor(stepRepository, (step, ct) =>
                step.Name == "Second" ? throw new InvalidOperationException("boom") : Task.CompletedTask),
            new CompensationHandler(compensationRepository, stepRepository,
                Microsoft.Extensions.Logging.Abstractions.NullLogger<CompensationHandler>.Instance, options),
            new TimeoutManager(Microsoft.Extensions.Logging.Abstractions.NullLogger<TimeoutManager>.Instance, options),
            new SagaStore(sagaRepository, stepRepository,
                Microsoft.Extensions.Logging.Abstractions.NullLogger<SagaStore>.Instance),
            logger,
            options);

        var definition = new SagaDefinition("FailingCompensation", "Compensation update failure test");
        definition.AddStep(new SagaStepDefinition("First", "TestService", "http://service/one", "http://service/undo-one") { MaxRetries = 0 });
        definition.AddStep(new SagaStepDefinition("Second", "TestService", "http://service/two", "http://service/undo-two") { MaxRetries = 0 });

        var saga = await service.StartSagaAsync(definition, "corr-comp-fail", CancellationToken.None);

        saga.Status.Should().Be(SagaStatus.Failed);
        saga.Status.Should().NotBe(SagaStatus.Compensated);
        saga.FailureReason.Should().Be("1 step compensation(s) failed");
        saga.FailedAt.Should().NotBeNull();

        var steps = (await stepRepository.GetBySagaIdAsync(saga.Id)).ToDictionary(s => s.Name);
        steps["First"].Status.Should().Be(SagaStepStatus.Completed);
        steps["Second"].Status.Should().Be(SagaStepStatus.Failed);

        var compensations = await compensationRepository.GetBySagaIdAsync(saga.Id);
        compensations.Should().ContainSingle(c => c.StepId == steps["First"].Id && c.Status == CompensationStatus.Failed);
    }
}
