#nullable enable
// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

using System.Collections.Generic;
using System.Threading.Tasks;
using SagaOrchestrator.Infrastructure.Events;

namespace SagaOrchestrator.Application.Services;

/// <summary>
/// Abstraction for a dead-letter sink that stores events which failed processing
/// after exhausting all retry attempts. Implementations provide durable or
/// in-memory storage for later inspection and manual replay.
/// </summary>
public interface IDeadLetterSink
{
    /// <summary>
    /// Adds a dead-letter entry to the sink.
    /// </summary>
    /// <param name="entry">The dead-letter entry to store.</param>
    /// <returns>A task representing the asynchronous operation.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="entry"/> is <c>null</c>.</exception>
    Task AddAsync(DeadLetterEntry entry);

    /// <summary>
    /// Retrieves all dead-letter entries currently in the sink.
    /// </summary>
    /// <returns>A read-only list of all stored dead-letter entries.</returns>
    Task<IReadOnlyList<DeadLetterEntry>> GetAllAsync();

    /// <summary>
    /// Clears all entries from the dead-letter sink.
    /// </summary>
    /// <returns>A task representing the asynchronous operation.</returns>
    Task ClearAsync();
}

/// <summary>
/// Represents an event that failed processing and was moved to the dead-letter sink.
/// </summary>
/// <param name="EventId">Unique identifier of the failed event.</param>
/// <param name="EventType">The type name of the event (e.g., "SagaCreatedEvent").</param>
/// <param name="EventData">JSON-serialized event payload for later replay or inspection.</param>
/// <param name="FailureReason">The exception message or reason for the final failure.</param>
/// <param name="RetryCount">Number of retry attempts made before giving up.</param>
/// <param name="FailedAt">UTC timestamp when the event was moved to the dead-letter sink.</param>
/// <param name="OriginalEvent">The original domain event instance (for in-memory inspection).</param>
public record DeadLetterEntry(
    string EventId,
    string EventType,
    string EventData,
    string FailureReason,
    int RetryCount,
    DateTime FailedAt,
    DomainEvent? OriginalEvent = null
);