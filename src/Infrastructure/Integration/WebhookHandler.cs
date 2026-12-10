#nullable enable
// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

using Microsoft.Extensions.Http;
using Microsoft.Extensions.Logging;
using SagaOrchestrator.Core.Extensions;
using SagaOrchestrator.Infrastructure.Events;
using SagaOrchestrator.Infrastructure.Resilience;

namespace SagaOrchestrator.Infrastructure.Integration;

/// <summary>
/// Webhook handler for sending saga events to external systems.
/// Manages webhook subscriptions and reliable delivery of events.
/// </summary>
public interface IWebhookHandler
{
    Task SubscribeWebhookAsync(string url, string[] eventTypes);
    Task UnsubscribeWebhookAsync(string url);
    Task SendWebhookAsync<T>(string url, T @event) where T : DomainEvent;
    Task SendWebhookAsync<T>(string url, T @event, CancellationToken cancellationToken) where T : DomainEvent;
    List<WebhookSubscription> GetSubscriptions();
}

public class WebhookHandler : IWebhookHandler
{
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IEventBus _eventBus;
    private readonly ILogger<WebhookHandler> _logger;
    private readonly List<WebhookSubscription> _subscriptions;
    private readonly object _lock = new();

    private const string WebhookHttpClientName = "webhook";
    private const string JsonContentType = "application/json";

    public WebhookHandler(
        IHttpClientFactory httpClientFactory,
        IEventBus eventBus,
        ILogger<WebhookHandler> logger)
    {
        _httpClientFactory = httpClientFactory ?? throw new ArgumentNullException(nameof(httpClientFactory));
        _eventBus = eventBus ?? throw new ArgumentNullException(nameof(eventBus));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _subscriptions = new();
    }

    public async Task SubscribeWebhookAsync(string url, string[] eventTypes)
    {
        if (string.IsNullOrWhiteSpace(url))
            throw new ArgumentException("Webhook URL cannot be null or empty", nameof(url));

        url.ValidateUrl(nameof(url));

        lock (_lock)
        {
            var existing = _subscriptions.FirstOrDefault(s => s.Url == url);
            if (existing != null)
            {
                existing.EventTypes = eventTypes;
                existing.LastUpdated = DateTime.UtcNow;
            }
            else
            {
                _subscriptions.Add(new WebhookSubscription
                {
                    Id = Guid.NewGuid().ToString(),
                    Url = url,
                    EventTypes = eventTypes,
                    CreatedAt = DateTime.UtcNow,
                    IsActive = true
                });
            }
        }

        _logger.LogInformation("Webhook subscribed | Url: {Url}, Events: {EventCount}", url, eventTypes.Length);

        // Subscribe to event bus for all event types
        await _eventBus.PublishAsync(new WebhookRegisteredEvent
        {
            WebhookUrl = url,
            EventTypes = string.Join(", ", eventTypes)
        });
    }

    public async Task UnsubscribeWebhookAsync(string url)
    {
        lock (_lock)
        {
            var subscription = _subscriptions.FirstOrDefault(s => s.Url == url);
            if (subscription != null)
            {
                subscription.IsActive = false;
                _subscriptions.Remove(subscription);
            }
        }

        _logger.LogInformation("Webhook unsubscribed | Url: {Url}", url);
    }

    public Task SendWebhookAsync<T>(string url, T @event) where T : DomainEvent
        => SendWebhookAsync(url, @event, CancellationToken.None);

    public async Task SendWebhookAsync<T>(string url, T @event, CancellationToken cancellationToken) where T : DomainEvent
    {
        if (@event == null)
            throw new ArgumentNullException(nameof(@event));

        // Use the named client configured with resilience policies (retry + circuit breaker)
        var client = _httpClientFactory.CreateClient(WebhookHttpClientName);
        using var request = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(
                System.Text.Json.JsonSerializer.Serialize(@event),
                System.Text.Encoding.UTF8,
                JsonContentType)
        };

        // Webhook POSTs are not inherently idempotent; flag as retryable since the caller
        // handles deduplication via event IDs and the circuit breaker prevents cascade failures.
        request.AllowRetry();

        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        if (response.IsSuccessStatusCode)
        {
            _logger.LogInformation(
                "Webhook delivered successfully | Url: {Url}, EventType: {EventType}",
                url, @event.EventType);
        }
        else
        {
            _logger.LogWarning("Webhook delivery failed with status {StatusCode} | Url: {Url}, EventType: {EventType}",
                response.StatusCode, url, @event.EventType);
            throw new HttpRequestException($"Webhook delivery failed with status {response.StatusCode}.");
        }
    }

    public List<WebhookSubscription> GetSubscriptions()
    {
        lock (_lock)
        {
            return _subscriptions.Where(s => s.IsActive).ToList();
        }
    }
}

public class WebhookSubscription
{
    public string Id { get; set; } = string.Empty;
    public string Url { get; set; } = string.Empty;
    public string[] EventTypes { get; set; } = [];
    public DateTime CreatedAt { get; set; }
    public DateTime LastUpdated { get; set; }
    public bool IsActive { get; set; }
    public int DeliveryCount { get; set; }
    public int FailureCount { get; set; }
}

public class WebhookRegisteredEvent : DomainEvent
{
    public string WebhookUrl { get; set; } = string.Empty;
    public string EventTypes { get; set; } = string.Empty;
}
