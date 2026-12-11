#nullable enable

using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using SagaOrchestrator.Application.Services;
using SagaOrchestrator.Configuration;
using SagaOrchestrator.Core.Domain.Enums;
using SagaOrchestrator.Core.Domain.Models;
using SagaOrchestrator.Data.Repositories;
using Xunit;

namespace SagaOrchestrator.Tests;

/// <summary>
/// Verifies the order in which <see cref="CompensationHandler"/> compensates completed steps for each
/// <see cref="CompensationStrategy"/>, and that the Manual strategy leaves steps for a person to roll back.
/// </summary>
public class CompensationHandlerTests
{
    private readonly InMemoryCompensationTransactionRepository _compensations = new();
    private readonly Mock<ISagaStepRepository> _stepRepository = new();
    private readonly List<string> _compensatedNames = new();

    public CompensationHandlerTests()
    {
        _stepRepository
            .Setup(r => r.UpdateAsync(It.IsAny<SagaStep>()))
            .Callback<SagaStep>(step =>
            {
                if (step.Status == SagaStepStatus.Compensated)
                    _compensatedNames.Add(step.Name);
            })
            .ReturnsAsync((SagaStep step) => step);
    }

    private CompensationHandler CreateHandler() => new(
        _compensations,
        _stepRepository.Object,
        NullLogger<CompensationHandler>.Instance,
        Options.Create(new SagaOptions()));

    private static Saga CreateSaga(CompensationStrategy strategy) => new()
    {
        Id = "saga-compensation-order",
        Definition = new SagaDefinition("CompensationOrder", "Compensation ordering test")
        {
            CompensationStrategy = strategy
        }
    };

    private static SagaStep CreateStep(string sagaId, string name, int order, SagaStepStatus status)
    {
        var step = new SagaStep { SagaId = sagaId, Status = status };
        step.Initialize(name, order, "http://service/action", $"http://service/undo-{name}");
        return step;
    }

    [Fact]
    public async Task ReverseOrder_CompensatesHighestOrderFirst()
    {
        var saga = CreateSaga(CompensationStrategy.ReverseOrder);
        var steps = new List<SagaStep>
        {
            CreateStep(saga.Id, "A", 1, SagaStepStatus.Completed),
            CreateStep(saga.Id, "B", 2, SagaStepStatus.Completed),
            CreateStep(saga.Id, "C", 3, SagaStepStatus.Completed)
        };

        var failed = await CreateHandler().CompensateAsync(saga, steps);

        failed.Should().Be(0);
        _compensatedNames.Should().Equal("C", "B", "A");
    }

    [Fact]
    public async Task ForwardOrder_CompensatesLowestOrderFirst()
    {
        var saga = CreateSaga(CompensationStrategy.ForwardOrder);
        var steps = new List<SagaStep>
        {
            CreateStep(saga.Id, "C", 3, SagaStepStatus.Completed),
            CreateStep(saga.Id, "A", 1, SagaStepStatus.Completed),
            CreateStep(saga.Id, "B", 2, SagaStepStatus.Completed)
        };

        var failed = await CreateHandler().CompensateAsync(saga, steps);

        failed.Should().Be(0);
        _compensatedNames.Should().Equal("A", "B", "C");
    }

    [Fact]
    public async Task Parallel_CompensatesEveryCompletedStep()
    {
        var saga = CreateSaga(CompensationStrategy.Parallel);
        var steps = new List<SagaStep>
        {
            CreateStep(saga.Id, "A", 1, SagaStepStatus.Completed),
            CreateStep(saga.Id, "B", 2, SagaStepStatus.Completed),
            CreateStep(saga.Id, "C", 3, SagaStepStatus.Completed)
        };

        var failed = await CreateHandler().CompensateAsync(saga, steps);

        failed.Should().Be(0);
        _compensatedNames.Should().BeEquivalentTo(new[] { "A", "B", "C" });
    }

    [Fact]
    public async Task FromFailurePoint_CompensatesOnlyStepsBeforeFailedStepInReverse()
    {
        var saga = CreateSaga(CompensationStrategy.FromFailurePoint);
        var a = CreateStep(saga.Id, "A", 1, SagaStepStatus.Completed);
        var b = CreateStep(saga.Id, "B", 2, SagaStepStatus.Completed);
        var c = CreateStep(saga.Id, "C", 3, SagaStepStatus.Failed);
        var d = CreateStep(saga.Id, "D", 4, SagaStepStatus.Completed);
        var e = CreateStep(saga.Id, "E", 5, SagaStepStatus.Pending);
        var steps = new List<SagaStep> { a, b, c, d, e };

        var failed = await CreateHandler().CompensateAsync(saga, steps);

        failed.Should().Be(0);
        _compensatedNames.Should().Equal("B", "A");
        d.Status.Should().Be(SagaStepStatus.Completed);
        e.Status.Should().Be(SagaStepStatus.Pending);
        c.Status.Should().Be(SagaStepStatus.Failed);
    }

    [Fact]
    public async Task FromFailurePoint_TimedOutStepIsTreatedAsFailurePoint()
    {
        var saga = CreateSaga(CompensationStrategy.FromFailurePoint);
        var steps = new List<SagaStep>
        {
            CreateStep(saga.Id, "A", 1, SagaStepStatus.Completed),
            CreateStep(saga.Id, "B", 2, SagaStepStatus.TimedOut),
            CreateStep(saga.Id, "C", 3, SagaStepStatus.Completed)
        };

        await CreateHandler().CompensateAsync(saga, steps);

        _compensatedNames.Should().Equal("A");
    }

    [Fact]
    public async Task FromFailurePoint_WithoutFailedStep_CompensatesAllCompletedStepsInReverse()
    {
        var saga = CreateSaga(CompensationStrategy.FromFailurePoint);
        var steps = new List<SagaStep>
        {
            CreateStep(saga.Id, "A", 1, SagaStepStatus.Completed),
            CreateStep(saga.Id, "B", 2, SagaStepStatus.Completed),
            CreateStep(saga.Id, "C", 3, SagaStepStatus.Completed)
        };

        await CreateHandler().CompensateAsync(saga, steps);

        _compensatedNames.Should().Equal("C", "B", "A");
    }

    [Fact]
    public async Task Manual_LeavesCompletedStepsUncompensatedWithPendingTransactions()
    {
        var saga = CreateSaga(CompensationStrategy.Manual);
        var a = CreateStep(saga.Id, "A", 1, SagaStepStatus.Completed);
        var b = CreateStep(saga.Id, "B", 2, SagaStepStatus.Completed);
        var c = CreateStep(saga.Id, "C", 3, SagaStepStatus.Failed);
        var steps = new List<SagaStep> { a, b, c };

        var failed = await CreateHandler().CompensateAsync(saga, steps);

        failed.Should().Be(0);
        _compensatedNames.Should().BeEmpty();
        _stepRepository.Verify(r => r.UpdateAsync(It.IsAny<SagaStep>()), Times.Never);
        a.Status.Should().Be(SagaStepStatus.Completed);
        b.Status.Should().Be(SagaStepStatus.Completed);
        c.Status.Should().Be(SagaStepStatus.Failed);

        var transactions = await _compensations.GetBySagaIdAsync(saga.Id);
        transactions.Should().HaveCount(2);
        transactions.Should().OnlyContain(t => t.Status == CompensationStatus.Pending);
        transactions.Select(t => t.StepId).Should().BeEquivalentTo(new[] { a.Id, b.Id });
    }
}
