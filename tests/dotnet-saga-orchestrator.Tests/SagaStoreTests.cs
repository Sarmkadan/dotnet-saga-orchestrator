#nullable enable
// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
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

public class SagaStoreTests
{
    private static readonly DateTime BaseTime = new(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);

    private static (SagaStore Store, InMemorySagaRepository Sagas, InMemorySagaStepRepository Steps) CreateStore()
    {
        var sagas = new InMemorySagaRepository();
        var steps = new InMemorySagaStepRepository();
        var store = new SagaStore(sagas, steps, NullLogger<SagaStore>.Instance);
        return (store, sagas, steps);
    }

    private static Saga CreateSaga(string id, SagaStatus status, DateTime startedAt, DateTime? completedAt = null)
    {
        return new Saga
        {
            Id = id,
            CorrelationId = $"corr-{id}",
            Definition = new SagaDefinition { Id = $"def-{id}" },
            Status = status,
            StartedAt = startedAt,
            CompletedAt = completedAt
        };
    }

    [Fact]
    public async Task SaveSnapshotAsync_AppendsJsonSnapshotAndPersistsViaUpdate()
    {
        // Arrange
        var (store, sagas, _) = CreateStore();
        var original = CreateSaga("s1", SagaStatus.Pending, BaseTime);
        await sagas.CreateAsync(original);

        var running = CreateSaga("s1", SagaStatus.Running, BaseTime);

        // Act
        await store.SaveSnapshotAsync(running);
        await store.SaveSnapshotAsync(CreateSaga("s1", SagaStatus.Completed, BaseTime, BaseTime.AddMilliseconds(50)));

        // Assert: snapshots are appended in order and are valid JSON of the saga at the time
        var history = store.GetSnapshotHistory("s1");
        history.Should().HaveCount(2);
        JsonSerializer.Deserialize<Saga>(history[0])!.Status.Should().Be(SagaStatus.Running);
        JsonSerializer.Deserialize<Saga>(history[1])!.Status.Should().Be(SagaStatus.Completed);

        // Assert: the repository holds the last saved state (UpdateAsync was called)
        var persisted = await sagas.GetByIdAsync("s1");
        persisted!.Status.Should().Be(SagaStatus.Completed);
        persisted.CompletedAt.Should().Be(BaseTime.AddMilliseconds(50));
    }

    [Fact]
    public async Task GetSnapshotHistory_ReturnsCopy_MutatingResultDoesNotAffectStore()
    {
        // Arrange
        var (store, sagas, _) = CreateStore();
        await sagas.CreateAsync(CreateSaga("s1", SagaStatus.Running, BaseTime));
        await store.SaveSnapshotAsync(CreateSaga("s1", SagaStatus.Running, BaseTime));

        // Act
        var returned = store.GetSnapshotHistory("s1");
        returned.Add("{\"injected\":true}");
        returned.Clear();

        // Assert
        var fresh = store.GetSnapshotHistory("s1");
        fresh.Should().HaveCount(1);
        fresh[0].Should().NotContain("injected");
    }

    [Fact]
    public void GetSnapshotHistory_UnknownSagaId_ReturnsEmptyList()
    {
        var (store, _, _) = CreateStore();

        var history = store.GetSnapshotHistory("does-not-exist");

        history.Should().NotBeNull();
        history.Should().BeEmpty();
    }

    [Fact]
    public async Task LoadFullSagaAsync_UnknownId_ReturnsNull()
    {
        var (store, _, _) = CreateStore();

        var loaded = await store.LoadFullSagaAsync("missing");

        loaded.Should().BeNull();
    }

    [Fact]
    public async Task LoadFullSagaAsync_KnownId_PopulatesStepsOrderedByOrder()
    {
        // Arrange
        var (store, sagas, steps) = CreateStore();
        await sagas.CreateAsync(CreateSaga("s1", SagaStatus.Running, BaseTime));
        await sagas.CreateAsync(CreateSaga("other", SagaStatus.Running, BaseTime));

        await steps.CreateAsync(new SagaStep { SagaId = "s1", Name = "Second", Order = 2 });
        await steps.CreateAsync(new SagaStep { SagaId = "s1", Name = "First", Order = 1 });
        await steps.CreateAsync(new SagaStep { SagaId = "other", Name = "Unrelated", Order = 1 });

        // Act
        var loaded = await store.LoadFullSagaAsync("s1");

        // Assert
        loaded.Should().NotBeNull();
        loaded!.Id.Should().Be("s1");
        loaded.Steps.Select(s => s.Name).Should().Equal("First", "Second");
    }

    [Fact]
    public async Task GetStatisticsAsync_CountsCompletedAndFailedAndAveragesFinishedSagas()
    {
        // Arrange
        var (store, sagas, _) = CreateStore();
        await sagas.CreateAsync(CreateSaga("completed", SagaStatus.Completed, BaseTime, BaseTime.AddMilliseconds(100)));
        await sagas.CreateAsync(CreateSaga("compensated", SagaStatus.Compensated, BaseTime, BaseTime.AddMilliseconds(300)));
        await sagas.CreateAsync(CreateSaga("failed", SagaStatus.Failed, BaseTime));
        // Running saga started long before the others: must not contribute to the average.
        await sagas.CreateAsync(CreateSaga("running", SagaStatus.Running, BaseTime.AddHours(-5)));

        // Act
        var stats = await store.GetStatisticsAsync();

        // Assert
        stats["total"].Should().Be(4);
        stats["completed"].Should().Be(1);
        stats["failed"].Should().Be(2);
        stats["avg_duration_ms"].Should().Be(200);
    }

    [Fact]
    public async Task GetStatisticsAsync_NoCompletedSagas_ReturnsZeroAverage()
    {
        // Arrange
        var (store, sagas, _) = CreateStore();
        await sagas.CreateAsync(CreateSaga("running", SagaStatus.Running, BaseTime));
        await sagas.CreateAsync(CreateSaga("failed", SagaStatus.Failed, BaseTime));

        // Act
        var stats = await store.GetStatisticsAsync();

        // Assert
        stats["total"].Should().Be(2);
        stats["completed"].Should().Be(0);
        stats["failed"].Should().Be(1);
        stats["avg_duration_ms"].Should().Be(0);
    }

    [Fact]
    public async Task GetStatisticsAsync_EmptyStore_ReturnsAllZero()
    {
        var (store, _, _) = CreateStore();

        var stats = await store.GetStatisticsAsync();

        stats.Values.Should().OnlyContain(v => v == 0);
        stats.Keys.Should().BeEquivalentTo(new[] { "total", "completed", "failed", "avg_duration_ms" });
    }

    [Fact]
    public async Task SaveSnapshotAsync_ExceedsMaxSnapshotsPerSaga_DropsOldestSnapshots()
    {
        // Arrange
        var sagas = new InMemorySagaRepository();
        var options = new SagaOptions();
        options.WorkerPolicies.MaxSnapshotsPerSaga = 3;
        var store = new SagaStore(sagas, new InMemorySagaStepRepository(), NullLogger<SagaStore>.Instance, Options.Create(options));
        await sagas.CreateAsync(CreateSaga("s1", SagaStatus.Pending, BaseTime));

        // Act: five snapshots with distinct statuses, saved in order
        var statuses = new[] { SagaStatus.Pending, SagaStatus.Initialized, SagaStatus.Running, SagaStatus.Compensating, SagaStatus.Completed };
        foreach (var status in statuses)
        {
            await store.SaveSnapshotAsync(CreateSaga("s1", status, BaseTime));
        }

        // Assert: only the newest three remain, in chronological order
        var history = store.GetSnapshotHistory("s1");
        history.Should().HaveCount(3);
        history.Select(json => JsonSerializer.Deserialize<Saga>(json)!.Status)
            .Should().Equal(SagaStatus.Running, SagaStatus.Compensating, SagaStatus.Completed);
    }

    [Fact]
    public async Task PurgeOldSnapshotsAsync_TerminalStatuses_PurgesAllOlderTerminalSagas()
    {
        // Arrange
        var (store, sagas, _) = CreateStore();
        var terminal = new[]
        {
            SagaStatus.Completed, SagaStatus.Failed, SagaStatus.Compensated,
            SagaStatus.Aborted, SagaStatus.TimedOut, SagaStatus.Cancelled
        };

        foreach (var status in terminal)
        {
            var id = status.ToString().ToLowerInvariant();
            // Failed/Aborted/Cancelled have no CompletedAt; FailedAt must be used as the end time
            var saga = CreateSaga(id, status, BaseTime, status == SagaStatus.Completed ? BaseTime.AddMilliseconds(10) : null);
            if (status is not SagaStatus.Completed)
                saga.FailedAt = BaseTime.AddMilliseconds(10);

            await sagas.CreateAsync(saga);
            await store.SaveSnapshotAsync(saga);
        }

        // Act
        var purged = await store.PurgeOldSnapshotsAsync(TimeSpan.FromHours(1));

        // Assert
        purged.Should().Be(terminal.Length);
        foreach (var status in terminal)
        {
            store.GetSnapshotHistory(status.ToString().ToLowerInvariant()).Should().BeEmpty(because: status.ToString());
        }
    }

    [Fact]
    public async Task PurgeOldSnapshotsAsync_RecentTerminalSaga_IsKept()
    {
        // Arrange
        var (store, sagas, _) = CreateStore();
        var recentAborted = CreateSaga("recent", SagaStatus.Aborted, DateTime.UtcNow.AddMinutes(-5));
        recentAborted.FailedAt = DateTime.UtcNow.AddMinutes(-5);
        await sagas.CreateAsync(recentAborted);
        await store.SaveSnapshotAsync(recentAborted);

        // Act
        var purged = await store.PurgeOldSnapshotsAsync(TimeSpan.FromHours(1));

        // Assert
        purged.Should().Be(0);
        store.GetSnapshotHistory("recent").Should().HaveCount(1);
    }

    [Fact]
    public async Task PurgeOldSnapshotsAsync_RunningAndCompensatingSagas_AreNeverPurged()
    {
        // Arrange
        var (store, sagas, _) = CreateStore();
        var nonTerminal = new[] { SagaStatus.Pending, SagaStatus.Initialized, SagaStatus.Running, SagaStatus.Compensating };

        foreach (var status in nonTerminal)
        {
            var id = status.ToString().ToLowerInvariant();
            var saga = CreateSaga(id, status, BaseTime);
            await sagas.CreateAsync(saga);
            await store.SaveSnapshotAsync(saga);
        }

        // Act
        var purged = await store.PurgeOldSnapshotsAsync(TimeSpan.FromHours(1));

        // Assert
        purged.Should().Be(0);
        foreach (var status in nonTerminal)
        {
            store.GetSnapshotHistory(status.ToString().ToLowerInvariant()).Should().HaveCount(1, because: status.ToString());
        }
    }

    [Fact]
    public async Task SaveSnapshotAsync_ConcurrentCallsForSameSaga_RecordsEverySnapshot()
    {
        // Arrange
        var (store, sagas, _) = CreateStore();
        var saga = CreateSaga("s1", SagaStatus.Running, BaseTime);
        await sagas.CreateAsync(saga);

        // Act
        var tasks = Enumerable.Range(0, 50)
            .Select(_ => Task.Run(() => store.SaveSnapshotAsync(saga)))
            .ToArray();
        await Task.WhenAll(tasks);

        // Assert
        store.GetSnapshotHistory("s1").Should().HaveCount(50);
    }
}
