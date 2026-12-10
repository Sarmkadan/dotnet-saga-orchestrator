#nullable enable
// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

using System.Net;
using SagaOrchestrator.Core.Extensions;
using SagaOrchestrator.Core.Utilities;

namespace SagaOrchestrator.Infrastructure.Resilience;

/// <summary>
/// Delegating handler that applies retry-with-jitter and per-client circuit-breaker policies
/// to outgoing HTTP requests. Automatic retries only apply to inherently idempotent methods
/// (GET, HEAD, OPTIONS, PUT, DELETE) or requests explicitly flagged via
/// <see cref="HttpRequestRetryOptions.AllowRetry"/> - non-idempotent calls such as saga step
/// POSTs are sent at most once so compensation logic cannot double-execute.
/// </summary>
public sealed class PolicyHttpMessageHandler : DelegatingHandler
{
    private static readonly HashSet<HttpMethod> IdempotentMethods = new()
    {
        HttpMethod.Get,
        HttpMethod.Head,
        HttpMethod.Options,
        HttpMethod.Put,
        HttpMethod.Delete
    };

    private readonly ICircuitBreaker _circuitBreaker;
    private readonly RetryPolicy _retryPolicy;

    /// <summary>
    /// Creates a handler that applies the given <paramref name="retryPolicy"/> and <paramref name="circuitBreaker"/>
    /// to requests issued for the named client.
    /// </summary>
    /// <param name="circuitBreaker">The circuit breaker to apply.</param>
    /// <param name="retryPolicy">The retry policy to apply.</param>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="circuitBreaker"/> or <paramref name="retryPolicy"/> is null.</exception>
    public PolicyHttpMessageHandler(ICircuitBreaker circuitBreaker, RetryPolicy retryPolicy)
    {
        _circuitBreaker = circuitBreaker ?? throw new ArgumentNullException(nameof(circuitBreaker));
        _retryPolicy = retryPolicy ?? throw new ArgumentNullException(nameof(retryPolicy));
    }

    /// <inheritdoc />
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="request"/> is null.</exception>
    /// <exception cref="HttpRequestException">Thrown when the circuit breaker for this client is open.</exception>
    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        var identifier = request.RequestUri?.Host ?? "unknown";
        var canAutoRetry = IsAutoRetryable(request);

        try
        {
            return await _circuitBreaker.ExecuteAsync(
                async ct => await SendWithRetryAsync(request, canAutoRetry, ct),
                identifier,
                cancellationToken);
        }
        catch (InvalidOperationException ex) when (ex.Message.Contains("Circuit breaker is open", StringComparison.Ordinal))
        {
            throw new HttpRequestException(
                $"Circuit breaker is open for client '{identifier}'; request rejected without attempting delivery.",
                ex);
        }
    }

    private async Task<HttpResponseMessage> SendWithRetryAsync(
        HttpRequestMessage request,
        bool canAutoRetry,
        CancellationToken cancellationToken)
    {
        var attempt = 1;

        while (true)
        {
            HttpResponseMessage response;
            try
            {
                response = await base.SendAsync(request, cancellationToken);
            }
            catch (HttpRequestException) when (canAutoRetry && attempt <= _retryPolicy.MaxRetries)
            {
                await DelayBeforeRetryAsync(attempt, cancellationToken);
                attempt++;
                continue;
            }
            catch (TaskCanceledException) when (canAutoRetry && attempt <= _retryPolicy.MaxRetries)
            {
                // Timeout / cancellation - retry if we have attempts remaining
                await DelayBeforeRetryAsync(attempt, cancellationToken);
                attempt++;
                continue;
            }

            if (!IsTransientFailure(response) || !canAutoRetry || attempt > _retryPolicy.MaxRetries)
                return response;

            // Transient failure on a retryable request with attempts remaining: back off and retry.
            response.Dispose();
            await DelayBeforeRetryAsync(attempt, cancellationToken);
            attempt++;
        }
    }

    private async Task DelayBeforeRetryAsync(int attempt, CancellationToken cancellationToken)
    {
        var delayMs = _retryPolicy.CalculateDelay(attempt);
        if (delayMs > 0)
            await Task.Delay(delayMs, cancellationToken);
    }

    private static bool IsAutoRetryable(HttpRequestMessage request) =>
        IdempotentMethods.Contains(request.Method) || request.IsRetryAllowed();

    private static bool IsTransientFailure(HttpResponseMessage response) =>
        (int)response.StatusCode >= 500 || response.StatusCode == HttpStatusCode.RequestTimeout;
}

/// <summary>
/// Marks an outgoing <see cref="HttpRequestMessage"/> as safe to retry automatically even though
/// its HTTP method is not inherently idempotent (for example, a saga step call that the caller
/// has verified is safe to re-issue, such as one guarded by an idempotency key).
/// </summary>
public static class HttpRequestRetryOptions
{
    /// <summary>
    /// The <see cref="HttpRequestOptions"/> key used to flag a request as explicitly retryable.
    /// </summary>
    public static readonly HttpRequestOptionsKey<bool> AllowRetryKey = new("AllowAutomaticRetry");

    /// <summary>
    /// Flags <paramref name="request"/> as explicitly safe to retry on transient failure.
    /// </summary>
    /// <param name="request">The request to flag.</param>
    /// <returns>The same request instance, for chaining.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="request"/> is null.</exception>
    public static HttpRequestMessage AllowRetry(this HttpRequestMessage request)
    {
        ArgumentNullException.ThrowIfNull(request);
        request.Options.Set(AllowRetryKey, true);
        return request;
    }

    /// <summary>
    /// Determines whether <paramref name="request"/> has been explicitly flagged as retryable.
    /// </summary>
    /// <param name="request">The request to inspect.</param>
    /// <returns>True if the request was flagged via <see cref="AllowRetry"/>.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="request"/> is null.</exception>
    public static bool IsRetryAllowed(this HttpRequestMessage request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return request.Options.TryGetValue(AllowRetryKey, out var allowed) && allowed;
    }
}
