#nullable enable
// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SagaOrchestrator.Application.Services;
using SagaOrchestrator.Configuration;
using Xunit;

namespace SagaOrchestrator.Tests;

/// <summary>
/// Unit tests for the <see cref="TimeoutManager"/> class.
/// Covers registration rules, callback delivery, cancellation, error handling and disposal.
/// </summary>
public class TimeoutManagerTests
{
    private static readonly TimeSpan WaitLimit = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Tests that registering a saga with a zero or negative timeout throws an <see cref="ArgumentOutOfRangeException"/>.
    /// </summary>
    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void RegisterSaga_NonPositiveTimeout_ThrowsArgumentOutOfRangeException(int seconds)
    {
        using var manager = CreateManager(NullLogger<TimeoutManager>.Instance);

        var act = () => manager.RegisterSaga("saga-1", TimeSpan.FromSeconds(seconds));

        act.Should().Throw<ArgumentOutOfRangeException>();
    }

    /// <summary>
    /// Tests that registering the same saga twice does not throw and keeps the first timer:
    /// the saga still times out on the original short deadline.
    /// </summary>
    [Fact]
    public async Task RegisterSaga_SameSagaTwice_DoesNotThrowAndKeepsFirstTimer()
    {
        using var manager = CreateManager(NullLogger<TimeoutManager>.Instance);
        var fired = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        manager.SetTimeoutCallback(id => fired.TrySetResult(id));

        manager.RegisterSaga("saga-1", TimeSpan.FromMilliseconds(100));
        var act = () => manager.RegisterSaga("saga-1", TimeSpan.FromHours(1));

        act.Should().NotThrow();
        var firedId = await fired.Task.WaitAsync(WaitLimit);
        firedId.Should().Be("saga-1");
    }

    /// <summary>
    /// Tests that the timeout callback fires exactly once with the saga identifier after the timeout elapses.
    /// </summary>
    [Fact]
    public async Task RegisterSaga_TimeoutElapses_InvokesCallbackOnceWithSagaId()
    {
        using var manager = CreateManager(NullLogger<TimeoutManager>.Instance);
        var fired = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var invocations = 0;
        manager.SetTimeoutCallback(id =>
        {
            Interlocked.Increment(ref invocations);
            fired.TrySetResult(id);
        });

        manager.RegisterSaga("saga-1", TimeSpan.FromMilliseconds(100));

        var firedId = await fired.Task.WaitAsync(WaitLimit);
        firedId.Should().Be("saga-1");
        invocations.Should().Be(1);
    }

    /// <summary>
    /// Tests that unregistering a saga before its deadline prevents the timeout callback from running.
    /// A second, later-expiring saga acts as a clock: once it fires, the cancelled one would have fired already.
    /// </summary>
    [Fact]
    public async Task UnregisterSaga_BeforeExpiry_PreventsCallback()
    {
        using var manager = CreateManager(NullLogger<TimeoutManager>.Instance);
        var cancelledFired = 0;
        var clockFired = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        manager.SetTimeoutCallback(id =>
        {
            if (id == "saga-cancelled")
                Interlocked.Increment(ref cancelledFired);
            else
                clockFired.TrySetResult(id);
        });

        manager.RegisterSaga("saga-cancelled", TimeSpan.FromMilliseconds(100));
        manager.UnregisterSaga("saga-cancelled");
        manager.RegisterSaga("saga-clock", TimeSpan.FromMilliseconds(300));

        await clockFired.Task.WaitAsync(WaitLimit);
        cancelledFired.Should().Be(0);
    }

    /// <summary>
    /// Tests that after the callback fires the saga is no longer monitored and has no elapsed time.
    /// </summary>
    [Fact]
    public async Task AfterTimeoutFires_SagaIsNoLongerMonitoredAndElapsedTimeIsNull()
    {
        using var manager = CreateManager(NullLogger<TimeoutManager>.Instance);
        var fired = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        manager.SetTimeoutCallback(id => fired.TrySetResult(id));

        manager.RegisterSaga("saga-1", TimeSpan.FromMilliseconds(100));
        await fired.Task.WaitAsync(WaitLimit);

        manager.GetMonitoredSagas().Should().NotContain("saga-1");
        manager.GetElapsedTime("saga-1").Should().BeNull();
    }

    /// <summary>
    /// Tests that an exception thrown by the timeout callback is swallowed and logged at error level
    /// with the saga identifier in the message.
    /// </summary>
    [Fact]
    public async Task TimeoutCallbackThrows_ExceptionIsSwallowedAndLogged()
    {
        var logger = new CapturingLogger();
        using var manager = CreateManager(logger);
        var boom = new InvalidOperationException("boom");
        manager.SetTimeoutCallback(_ => throw boom);

        manager.RegisterSaga("saga-1", TimeSpan.FromMilliseconds(100));

        await logger.ErrorLogged.Task.WaitAsync(WaitLimit);
        var entry = logger.Entries.Should().ContainSingle(e => e.Level == LogLevel.Error).Subject;
        entry.Exception.Should().BeSameAs(boom);
        entry.Message.Should().Contain("saga-1");
    }

    /// <summary>
    /// Tests that registering a saga after the manager has been disposed throws an <see cref="ObjectDisposedException"/>.
    /// </summary>
    [Fact]
    public void RegisterSaga_AfterDispose_ThrowsObjectDisposedException()
    {
        var manager = CreateManager(NullLogger<TimeoutManager>.Instance);
        manager.Dispose();

        var act = () => manager.RegisterSaga("saga-1", TimeSpan.FromSeconds(1));

        act.Should().Throw<ObjectDisposedException>();
    }

    /// <summary>
    /// Tests that disposing the manager stops pending timers so their callbacks never run.
    /// A second manager with a later deadline acts as a clock to show the first one would have fired.
    /// </summary>
    [Fact]
    public async Task Dispose_StopsPendingTimers()
    {
        var disposedManager = CreateManager(NullLogger<TimeoutManager>.Instance);
        var disposedFired = 0;
        disposedManager.SetTimeoutCallback(_ => Interlocked.Increment(ref disposedFired));
        disposedManager.RegisterSaga("saga-disposed", TimeSpan.FromMilliseconds(100));

        using var clockManager = CreateManager(NullLogger<TimeoutManager>.Instance);
        var clockFired = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        clockManager.SetTimeoutCallback(id => clockFired.TrySetResult(id));
        clockManager.RegisterSaga("saga-clock", TimeSpan.FromMilliseconds(300));

        disposedManager.Dispose();

        await clockFired.Task.WaitAsync(WaitLimit);
        disposedFired.Should().Be(0);
    }

    private static TimeoutManager CreateManager(ILogger<TimeoutManager> logger)
    {
        return new TimeoutManager(logger, Options.Create(new SagaOptions()));
    }

    /// <summary>
    /// Minimal <see cref="ILogger{TCategoryName}"/> that records every entry so tests can assert on it.
    /// </summary>
    private sealed class CapturingLogger : ILogger<TimeoutManager>
    {
        private readonly object _gate = new();
        private readonly List<LogEntry> _entries = new();

        /// <summary>Completes the first time an error-level entry is written.</summary>
        public TaskCompletionSource<bool> ErrorLogged { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>Snapshot of all entries written so far.</summary>
        public IReadOnlyList<LogEntry> Entries
        {
            get
            {
                lock (_gate)
                {
                    return _entries.ToArray();
                }
            }
        }

        /// <inheritdoc />
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        /// <inheritdoc />
        public bool IsEnabled(LogLevel logLevel) => true;

        /// <inheritdoc />
        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            lock (_gate)
            {
                _entries.Add(new LogEntry(logLevel, exception, formatter(state, exception)));
            }

            if (logLevel == LogLevel.Error)
                ErrorLogged.TrySetResult(true);
        }

        /// <summary>A single captured log entry.</summary>
        public sealed record LogEntry(LogLevel Level, Exception? Exception, string Message);
    }
}
