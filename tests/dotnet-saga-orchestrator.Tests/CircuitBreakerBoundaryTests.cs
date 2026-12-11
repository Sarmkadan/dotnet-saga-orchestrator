#nullable enable

using FluentAssertions;
using Moq;
using SagaOrchestrator.Infrastructure.Logging;
using SagaOrchestrator.Infrastructure.Resilience;
using Xunit;

namespace SagaOrchestrator.Tests;

/// <summary>
/// Boundary tests for <see cref="CircuitBreaker"/>: idle eviction, HalfOpen reporting without state
/// mutation, cancellation of a half-open probe, and reset. Uses <c>timeoutSeconds: 0</c> where the open
/// window must elapse immediately, so no test waits on the breaker timeout.
/// </summary>
public class CircuitBreakerBoundaryTests
{
    private static async Task TripAsync(CircuitBreaker breaker, string identifier)
    {
        await Assert.ThrowsAsync<InvalidOperationException>(() => breaker.ExecuteAsync(
            () => throw new InvalidOperationException("boom"), identifier));
    }

    [Fact]
    public async Task EvictStaleEntries_RemovesIdleClosedEntry_ButKeepsOpenEntryAndRecentClosedEntry()
    {
        var breaker = new CircuitBreaker(failureThreshold: 1, timeoutSeconds: 60);

        await TripAsync(breaker, "open-service");
        await breaker.ExecuteAsync(() => Task.CompletedTask, "idle-closed");

        // Make both the open entry and the idle closed entry older than the eviction window.
        await Task.Delay(200);

        await breaker.ExecuteAsync(() => Task.CompletedTask, "recent-closed");

        var evicted = breaker.EvictStaleEntries(TimeSpan.FromMilliseconds(100));

        // Only the idle Closed entry is removed; the recent Closed entry and the Open entry remain.
        evicted.Should().Be(1);
        breaker.GetState("open-service").Should().Be(CircuitBreakerState.Open);
    }

    [Fact]
    public async Task EvictStaleEntries_NeverRemovesOpenEntry_EvenWhenIdlePastWindow()
    {
        var breaker = new CircuitBreaker(failureThreshold: 1, timeoutSeconds: 60);

        await TripAsync(breaker, "open-service");
        await Task.Delay(200);

        var evicted = breaker.EvictStaleEntries(TimeSpan.FromMilliseconds(100));

        evicted.Should().Be(0);
        breaker.GetState("open-service").Should().Be(CircuitBreakerState.Open);
    }

    [Fact]
    public async Task GetState_AfterOpenWindowElapsed_ReportsHalfOpenWithoutConsumingProbe()
    {
        var breaker = new CircuitBreaker(failureThreshold: 1, timeoutSeconds: 0);
        await TripAsync(breaker, "service-a");

        // Reporting is repeatable and does not transition the breaker or take the probe slot.
        breaker.GetState("service-a").Should().Be(CircuitBreakerState.HalfOpen);
        breaker.GetState("service-a").Should().Be(CircuitBreakerState.HalfOpen);

        // The next call is still admitted as the single probe.
        var probeStarted = new TaskCompletionSource();
        var releaseProbe = new TaskCompletionSource();
        var secondCallRan = false;

        var probe = breaker.ExecuteAsync(
            async _ =>
            {
                probeStarted.SetResult();
                await releaseProbe.Task;
            },
            "service-a",
            CancellationToken.None);
        await probeStarted.Task;

        bool secondResult;
        try
        {
            secondResult = await breaker.ExecuteAsync(
                () =>
                {
                    secondCallRan = true;
                    return Task.CompletedTask;
                },
                "service-a");
        }
        finally
        {
            releaseProbe.SetResult();
        }

        (await probe).Should().BeTrue();
        secondResult.Should().BeFalse();
        secondCallRan.Should().BeFalse();
        breaker.GetState("service-a").Should().Be(CircuitBreakerState.Closed);
    }

    [Fact]
    public async Task ExecuteAsync_HalfOpenProbeCancelledByCallerToken_IsNotRecordedAsFailure_AndReleasesSlot()
    {
        var logger = new Mock<ISagaLogger>();
        var breaker = new CircuitBreaker(failureThreshold: 1, timeoutSeconds: 0, logger: logger.Object);
        await TripAsync(breaker, "service-a");

        using var cts = new CancellationTokenSource();
        var probeStarted = new TaskCompletionSource();

        var probe = breaker.ExecuteAsync(
            async ct =>
            {
                probeStarted.SetResult();
                await Task.Delay(Timeout.Infinite, ct);
            },
            "service-a",
            cts.Token);

        await probeStarted.Task;
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => probe);

        // A cancelled probe is not a failure: no HalfOpen -> Open transition is logged.
        logger.Verify(
            l => l.LogCircuitBreakerStateChanged("service-a", "HalfOpen -> Open", It.IsAny<object?>()),
            Times.Never);

        // The half-open slot was released, so the next call is admitted as a probe and closes the breaker.
        var invoked = false;
        var result = await breaker.ExecuteAsync(
            () =>
            {
                invoked = true;
                return Task.CompletedTask;
            },
            "service-a");

        result.Should().BeTrue();
        invoked.Should().BeTrue();
        breaker.GetState("service-a").Should().Be(CircuitBreakerState.Closed);
    }

    [Fact]
    public async Task ExecuteAsync_OperationCanceledExceptionWithDifferentToken_IsRecordedAsFailure()
    {
        var breaker = new CircuitBreaker(failureThreshold: 1, timeoutSeconds: 60);
        using var callerCts = new CancellationTokenSource();
        using var otherCts = new CancellationTokenSource();

        var act = () => breaker.ExecuteAsync(
            async _ =>
            {
                await Task.CompletedTask;
                throw new OperationCanceledException(otherCts.Token);
            },
            "service-a",
            callerCts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        breaker.GetState("service-a").Should().Be(CircuitBreakerState.Open);
    }

    [Fact]
    public async Task Reset_HalfOpenBreaker_ReturnsToClosedAndAdmitsExecution()
    {
        var breaker = new CircuitBreaker(failureThreshold: 1, timeoutSeconds: 0);
        await TripAsync(breaker, "service-a");
        breaker.GetState("service-a").Should().Be(CircuitBreakerState.HalfOpen);

        breaker.Reset("service-a");

        breaker.GetState("service-a").Should().Be(CircuitBreakerState.Closed);

        var invoked = false;
        var result = await breaker.ExecuteAsync(
            () =>
            {
                invoked = true;
                return Task.CompletedTask;
            },
            "service-a");

        result.Should().BeTrue();
        invoked.Should().BeTrue();
    }
}
