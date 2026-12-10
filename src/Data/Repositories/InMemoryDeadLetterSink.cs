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
using SagaOrchestrator.Application.Services;
using SagaOrchestrator.Infrastructure.Events;

namespace SagaOrchestrator.Data.Repositories;

/// <summary>
/// In-memory implementation of <see cref="IDeadLetterSink"/> for development and testing.
/// Stores dead-letter entries in a thread-safe collection.
/// </summary>
public class InMemoryDeadLetterSink : IDeadLetterSink
{
    private readonly List<DeadLetterEntry> _entries = new();
    private readonly object _lock = new();
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = false };

    /// <inheritdoc />
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="entry"/> is <c>null</c>.</exception>
    public Task AddAsync(DeadLetterEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);

        lock (_lock)
        {
            _entries.Add(entry);
        }

        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<DeadLetterEntry>> GetAllAsync()
    {
        lock (_lock)
        {
            return Task.FromResult<IReadOnlyList<DeadLetterEntry>>(_entries.AsReadOnly());
        }
    }

    /// <inheritdoc />
    public Task ClearAsync()
    {
        lock (_lock)
        {
            _entries.Clear();
        }

        return Task.CompletedTask;
    }

    /// <summary>
    /// Creates a <see cref="DeadLetterEntry"/> from a domain event and failure information.
    /// </summary>
    /// <param name="event">The domain event that failed processing.</param>
    /// <param name="failureReason">The reason for the failure.</param>
    /// <param name="retryCount">Number of retry attempts made.</param>
    /// <returns>A new <see cref="DeadLetterEntry"/> with serialized event data.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="event"/> is <c>null</c>.</exception>
    public static DeadLetterEntry CreateEntry(DomainEvent @event, string failureReason, int retryCount)
    {
        ArgumentNullException.ThrowIfNull(@event);
        ArgumentException.ThrowIfNullOrEmpty(failureReason);

        var eventData = JsonSerializer.Serialize(@event, JsonOptions);

        return new DeadLetterEntry(
            EventId: @event.EventId,
            EventType: @event.EventType,
            EventData: eventData,
            FailureReason: failureReason,
            RetryCount: retryCount,
            FailedAt: DateTime.UtcNow,
            OriginalEvent: @event
        );
    }
}