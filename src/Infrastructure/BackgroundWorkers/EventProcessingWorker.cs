#nullable enable
// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SagaOrchestrator.Application.Services;
using SagaOrchestrator.Configuration;
using SagaOrchestrator.Data.Repositories;
using SagaOrchestrator.Infrastructure.Events;

namespace SagaOrchestrator.Infrastructure.BackgroundWorkers;

/// <summary>
/// Background worker that processes and archives saga events.
/// Periodically polls the event bus and handles event persistence and cleanup.
/// Supports bounded retries with dead-lettering and graceful shutdown.
/// </summary>
public class EventProcessingWorker : BackgroundService
{
    private const int DefaultCheckIntervalSeconds = 10;
    private const int DefaultMaxEventsToKeep = 10000;
    private const int DefaultRecentEventsBatchSize = 100;
    private const int DefaultMaxRetries = 3;
    private static readonly TimeSpan DefaultRetryDelay = TimeSpan.FromSeconds(2);

    private readonly IEventBus _eventBus;
    private readonly IDeadLetterSink _deadLetterSink;
    private readonly ILogger<EventProcessingWorker> _logger;
    private readonly SagaOptions _options;

    private long _lastSuccessfulPollTicks = DateTime.MinValue.Ticks;
    private readonly object _lastPollLock = new();

    /// <summary>
    /// Gets the UTC timestamp of the last successful event poll cycle.
    /// Returns <see cref="DateTime.MinValue"/> if no successful poll has occurred yet.
    /// </summary>
    public DateTime LastSuccessfulPollUtc
    {
        get
        {
            lock (_lastPollLock)
            {
                return new DateTime(_lastSuccessfulPollTicks);
            }
        }
        private set
        {
            lock (_lastPollLock)
            {
                _lastSuccessfulPollTicks = value.Ticks;
            }
        }
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="EventProcessingWorker"/> class.
    /// </summary>
    /// <param name="eventBus">The event bus to poll for events.</param>
    /// <param name="deadLetterSink">The dead-letter sink for failed events.</param>
    /// <param name="logger">The logger instance.</param>
    /// <param name="options">Saga options containing worker configuration.</param>
    /// <exception cref="ArgumentNullException">Thrown when any parameter is <c>null</c>.</exception>
    public EventProcessingWorker(
        IEventBus eventBus,
        IDeadLetterSink deadLetterSink,
        ILogger<EventProcessingWorker> logger,
        IOptions<SagaOptions> options)
    {
        _eventBus = eventBus ?? throw new ArgumentNullException(nameof(eventBus));
        _deadLetterSink = deadLetterSink ?? throw new ArgumentNullException(nameof(deadLetterSink));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _options = options?.Value ?? throw new ArgumentNullException(nameof(options));
    }

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation("Event Processing Worker started");

        var checkInterval = TimeSpan.FromSeconds(_options.WorkerPolicies?.EventProcessingWorkerIntervalSeconds ?? DefaultCheckIntervalSeconds);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await ProcessEventsAsync(stoppingToken);

                // Update health signal only after successful processing
                LastSuccessfulPollUtc = DateTime.UtcNow;

                // Respect cancellation during delay
                await Task.Delay(checkInterval, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                // Expected during graceful shutdown
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error in event processing worker loop");
                // Brief delay before retry to avoid tight loop on persistent errors
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }

        _logger.LogInformation("Event Processing Worker stopped");
    }

    private async Task ProcessEventsAsync(CancellationToken stoppingToken)
    {
        var events = _eventBus.GetEventHistory();

        if (events.Count == 0)
            return;

        // Log event statistics
        var eventGroups = events
            .GroupBy(e => e.EventType)
            .ToDictionary(g => g.Key, g => g.Count());

        _logger.LogDebug("Event queue status | Total events: {Count}, Types: {Types}",
            events.Count,
            string.Join(", ", eventGroups.Select(kvp => $"{kvp.Key}:{kvp.Value}")));

        // Clean up old events if exceeding limit
        var maxEventsToKeep = _options.WorkerPolicies?.MaxEventsToKeep ?? DefaultMaxEventsToKeep;
        if (events.Count > maxEventsToKeep)
        {
            _logger.LogWarning("Event history exceeds limit | Current: {Count}, Max: {Max}",
                events.Count, maxEventsToKeep);
            _eventBus.ClearHistory();
        }

        // Process recent events (last RecentEventsBatchSize)
        var batchSize = _options.WorkerPolicies?.RecentEventsBatchSize ?? DefaultRecentEventsBatchSize;
        var recentEvents = events.TakeLast(batchSize).ToList();

        foreach (var @event in recentEvents)
        {
            // Check cancellation before each event to allow graceful shutdown
            stoppingToken.ThrowIfCancellationRequested();

            await ProcessEventWithRetryAsync(@event, stoppingToken);
        }
    }

    private async Task ProcessEventWithRetryAsync(DomainEvent @event, CancellationToken stoppingToken)
    {
        var maxRetries = _options.WorkerPolicies?.MaxRetries ?? DefaultMaxRetries;
        var retryDelayMs = _options.WorkerPolicies?.RetryDelayMs ?? (int)DefaultRetryDelay.TotalMilliseconds;
        var retryDelay = TimeSpan.FromMilliseconds(retryDelayMs);

        Exception? lastException = null;

        for (int attempt = 0; attempt <= maxRetries; attempt++)
        {
            // Check cancellation before each attempt
            stoppingToken.ThrowIfCancellationRequested();

            try
            {
                await ProcessEventAsync(@event, stoppingToken);
                return; // Success - exit retry loop
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                // Re-throw cancellation immediately to allow graceful shutdown
                throw;
            }
            catch (Exception ex)
            {
                lastException = ex;

                if (attempt < maxRetries)
                {
                    _logger.LogWarning(ex,
                        "Error processing event {EventId} (attempt {Attempt}/{MaxRetries}), retrying in {Delay}ms",
                        @event.EventId, attempt + 1, maxRetries + 1, retryDelay.TotalMilliseconds);

                    try
                    {
                        await Task.Delay(retryDelay, stoppingToken);
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                }
                else
                {
                    _logger.LogError(ex,
                        "Event {EventId} of type {EventType} failed after {MaxRetries} retries, moving to dead-letter sink",
                        @event.EventId, @event.EventType, maxRetries + 1);
                }
            }
        }

        // All retries exhausted - move to dead-letter sink
        if (lastException != null)
        {
            var entry = InMemoryDeadLetterSink.CreateEntry(@event, lastException.Message, maxRetries + 1);
            await _deadLetterSink.AddAsync(entry);
        }
    }

    private async Task ProcessEventAsync(DomainEvent @event, CancellationToken cancellationToken)
    {
        // Handle specific event types
        switch (@event)
        {
            case SagaCreatedEvent sagaCreated:
                await HandleSagaCreatedAsync(sagaCreated, cancellationToken);
                break;

            case SagaCompletedEvent sagaCompleted:
                await HandleSagaCompletedAsync(sagaCompleted, cancellationToken);
                break;

            case SagaFailedEvent sagaFailed:
                await HandleSagaFailedAsync(sagaFailed, cancellationToken);
                break;

            case CompensationStartedEvent compensationStarted:
                await HandleCompensationStartedAsync(compensationStarted, cancellationToken);
                break;

            case CompensationCompletedEvent compensationCompleted:
                await HandleCompensationCompletedAsync(compensationCompleted, cancellationToken);
                break;

            default:
                _logger.LogDebug("Unhandled event type: {EventType}", @event.EventType);
                break;
        }
    }

    private async Task HandleSagaCreatedAsync(SagaCreatedEvent @event, CancellationToken cancellationToken)
    {
        _logger.LogInformation(
            "Processing SagaCreated event | SagaId: {SagaId}, Name: {SagaName}",
            @event.SagaId, @event.SagaName);
        await Task.CompletedTask;
    }

    private async Task HandleSagaCompletedAsync(SagaCompletedEvent @event, CancellationToken cancellationToken)
    {
        _logger.LogInformation(
            "Processing SagaCompleted event | SagaId: {SagaId}, Duration: {Duration}ms",
            @event.SagaId, @event.DurationMs);
        await Task.CompletedTask;
    }

    private async Task HandleSagaFailedAsync(SagaFailedEvent @event, CancellationToken cancellationToken)
    {
        _logger.LogWarning(
            "Processing SagaFailed event | SagaId: {SagaId}, Error: {Error}",
            @event.SagaId, @event.ErrorMessage);
        await Task.CompletedTask;
    }

    private async Task HandleCompensationStartedAsync(CompensationStartedEvent @event, CancellationToken cancellationToken)
    {
        _logger.LogWarning(
            "Processing CompensationStarted event | SagaId: {SagaId}, Strategy: {Strategy}",
            @event.SagaId, @event.CompensationStrategy);
        await Task.CompletedTask;
    }

    private async Task HandleCompensationCompletedAsync(CompensationCompletedEvent @event, CancellationToken cancellationToken)
    {
        _logger.LogInformation(
            "Processing CompensationCompleted event | SagaId: {SagaId}, Steps: {Steps}",
            @event.SagaId, @event.CompensatedSteps);
        await Task.CompletedTask;
    }
}