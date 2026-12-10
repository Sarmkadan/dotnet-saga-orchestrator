#nullable enable
// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

using SagaOrchestrator.Core.Extensions;

namespace SagaOrchestrator.Infrastructure.RateLimiting;

/// <summary>
/// Token bucket rate limiter for API and service call throttling.
/// Implements sliding window rate limiting with configurable thresholds.
/// </summary>
public interface IRateLimiter
{
    /// <summary>
    /// Attempts to acquire a single permit from the bucket identified by <paramref name="key"/>.
    /// </summary>
    /// <param name="key">Bucket identifier; must not be null, empty, or whitespace.</param>
    /// <param name="requestsPerSecond">Bucket capacity; must be greater than zero.</param>
    /// <returns>True when a permit was acquired; otherwise false.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="key"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="key"/> is empty or consists only of white-space characters.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="requestsPerSecond"/> is not greater than zero.</exception>
    Task<bool> AllowAsync(string key, int requestsPerSecond);

    /// <summary>
    /// Gets a snapshot of the bucket identified by <paramref name="key"/>.
    /// </summary>
    /// <param name="key">Bucket identifier; must not be null, empty, or whitespace.</param>
    /// <returns>The current status, or an unlimited status when no bucket exists for the key.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="key"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="key"/> is empty or consists only of white-space characters.</exception>
    Task<RateLimitStatus> GetStatusAsync(string key);

    /// <summary>
    /// Removes the bucket identified by <paramref name="key"/>, if present.
    /// </summary>
    /// <param name="key">Bucket identifier; must not be null, empty, or whitespace.</param>
    /// <exception cref="ArgumentNullException"><paramref name="key"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="key"/> is empty or consists only of white-space characters.</exception>
    void Reset(string key);

    /// <summary>
    /// Waits until the bucket identified by <paramref name="key"/> holds enough permits or the timeout elapses.
    /// The bucket must already exist (created by <see cref="AllowAsync"/> or the overload that takes a rate);
    /// its capacity is never changed by this call. Returns false immediately when <paramref name="permits"/>
    /// exceeds the bucket capacity, because the request can never be satisfied.
    /// </summary>
    /// <param name="key">Bucket identifier; must not be null, empty, or whitespace.</param>
    /// <param name="permits">Number of permits to acquire; must be greater than zero.</param>
    /// <param name="timeout">Maximum time to wait; must be greater than zero.</param>
    /// <param name="cancellationToken">Token used to cancel the wait.</param>
    /// <returns>True when the permits were acquired; false when the timeout elapsed first or <paramref name="permits"/> exceeds the bucket capacity.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="key"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="key"/> is empty or consists only of white-space characters.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="permits"/> is not greater than zero, or <paramref name="timeout"/> is not positive.</exception>
    /// <exception cref="InvalidOperationException">No bucket exists for <paramref name="key"/>; the capacity is unknown, so create the bucket first.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    Task<bool> WaitAsync(string key, int permits, TimeSpan timeout, CancellationToken cancellationToken = default);

    /// <summary>
    /// Waits until the bucket identified by <paramref name="key"/> holds enough permits or the timeout elapses,
    /// creating the bucket with <paramref name="requestsPerSecond"/> as its capacity when it does not exist yet.
    /// When the bucket already exists, its capacity is kept and <paramref name="requestsPerSecond"/> is ignored,
    /// matching <see cref="AllowAsync"/>. Returns false immediately when <paramref name="permits"/> exceeds the capacity.
    /// </summary>
    /// <param name="key">Bucket identifier; must not be null, empty, or whitespace.</param>
    /// <param name="permits">Number of permits to acquire; must be greater than zero.</param>
    /// <param name="requestsPerSecond">Capacity and refill rate used only when the bucket is created; must be greater than zero.</param>
    /// <param name="timeout">Maximum time to wait; must be greater than zero.</param>
    /// <param name="cancellationToken">Token used to cancel the wait.</param>
    /// <returns>True when the permits were acquired; false when the timeout elapsed first or <paramref name="permits"/> exceeds the bucket capacity.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="key"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="key"/> is empty or consists only of white-space characters.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="permits"/> or <paramref name="requestsPerSecond"/> is not greater than zero, or <paramref name="timeout"/> is not positive.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    Task<bool> WaitAsync(string key, int permits, int requestsPerSecond, TimeSpan timeout, CancellationToken cancellationToken = default);
}

public class TokenBucketRateLimiter : IRateLimiter
{
    private const int SinglePermit = 1;
    private const int MinimumRetryDelayMilliseconds = 1;

    private readonly Dictionary<string, TokenBucket> _buckets = new();
    private readonly object _lock = new();

    private enum AcquireResult
    {
        Acquired,
        RetryLater,
        ExceedsCapacity
    }

    /// <inheritdoc />
    public Task<bool> AllowAsync(string key, int requestsPerSecond)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        requestsPerSecond.GreaterThan(0, nameof(requestsPerSecond));

        lock (_lock)
        {
            if (!_buckets.TryGetValue(key, out var bucket))
            {
                bucket = new TokenBucket(requestsPerSecond);
                _buckets[key] = bucket;
            }

            return Task.FromResult(bucket.TryAcquire(SinglePermit));
        }
    }

    /// <inheritdoc />
    public Task<RateLimitStatus> GetStatusAsync(string key)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);

        lock (_lock)
        {
            if (_buckets.TryGetValue(key, out var bucket))
            {
                return Task.FromResult(RateLimitStatus.CreateSnapshot(
                    bucket.AvailableTokens,
                    bucket.TotalTokens,
                    bucket.LastRefillTime,
                    bucket.AvailableTokens <= 0
                ));
            }

            return Task.FromResult(RateLimitStatus.NotLimited);
        }
    }

    /// <inheritdoc />
    public void Reset(string key)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);

        lock (_lock)
        {
            _buckets.Remove(key);
        }
    }

    /// <inheritdoc />
    public Task<bool> WaitAsync(string key, int permits, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        permits.GreaterThan(0, nameof(permits));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero((int)timeout.TotalMilliseconds, nameof(timeout));

        return WaitCoreAsync(key, permits, requestsPerSecond: null, timeout, cancellationToken);
    }

    /// <inheritdoc />
    public Task<bool> WaitAsync(string key, int permits, int requestsPerSecond, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        permits.GreaterThan(0, nameof(permits));
        requestsPerSecond.GreaterThan(0, nameof(requestsPerSecond));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero((int)timeout.TotalMilliseconds, nameof(timeout));

        return WaitCoreAsync(key, permits, requestsPerSecond, timeout, cancellationToken);
    }

    private async Task<bool> WaitCoreAsync(string key, int permits, int? requestsPerSecond, TimeSpan timeout, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var deadline = DateTime.UtcNow.Add(timeout);

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var result = TryAcquireCore(key, permits, requestsPerSecond, out var retryAfter);
            if (result == AcquireResult.Acquired)
            {
                return true;
            }

            if (result == AcquireResult.ExceedsCapacity)
            {
                return false;
            }

            var remainingTimeout = deadline - DateTime.UtcNow;
            if (remainingTimeout <= TimeSpan.Zero)
            {
                return false;
            }

            var minimumDelay = TimeSpan.FromMilliseconds(MinimumRetryDelayMilliseconds);
            var waitTime = retryAfter < minimumDelay ? minimumDelay : retryAfter;
            if (waitTime > remainingTimeout)
            {
                waitTime = remainingTimeout;
            }

            await Task.Delay(waitTime, cancellationToken);
        }
    }

    /// <summary>
    /// Attempts to take <paramref name="permits"/> from the bucket under the limiter lock. Creates the bucket with
    /// <paramref name="requestsPerSecond"/> when it is missing.
    /// </summary>
    /// <param name="key">Bucket identifier.</param>
    /// <param name="permits">Number of permits to acquire.</param>
    /// <param name="requestsPerSecond">Capacity for a bucket created by this call; null when the bucket must already exist.</param>
    /// <param name="retryAfter">Estimated time until the permits become available; zero unless the result is <see cref="AcquireResult.RetryLater"/>.</param>
    /// <exception cref="InvalidOperationException">The bucket is missing and <paramref name="requestsPerSecond"/> is null.</exception>
    private AcquireResult TryAcquireCore(string key, int permits, int? requestsPerSecond, out TimeSpan retryAfter)
    {
        lock (_lock)
        {
            if (!_buckets.TryGetValue(key, out var bucket))
            {
                if (requestsPerSecond is not int capacity)
                {
                    throw new InvalidOperationException(
                        $"No rate limit bucket exists for key '{key}'. Create it with AllowAsync or WaitAsync(key, permits, requestsPerSecond, timeout) first.");
                }

                bucket = new TokenBucket(capacity);
                _buckets[key] = bucket;
            }

            if (permits > bucket.TotalTokens)
            {
                retryAfter = TimeSpan.Zero;
                return AcquireResult.ExceedsCapacity;
            }

            if (bucket.TryAcquire(permits))
            {
                retryAfter = TimeSpan.Zero;
                return AcquireResult.Acquired;
            }

            retryAfter = bucket.TimeUntilAvailable(permits);
            return AcquireResult.RetryLater;
        }
    }

    private class TokenBucket
    {
        private int _availableTokens;
        private DateTime _lastRefillTime;
        private readonly int _totalTokens;
        private readonly object _stateLock = new();

        public int TotalTokens => _totalTokens;
        public int AvailableTokens => _availableTokens;
        public DateTime LastRefillTime => _lastRefillTime;

        public TokenBucket(int capacity)
        {
            _totalTokens = capacity;
            _availableTokens = capacity;
            _lastRefillTime = DateTime.UtcNow;
        }

        public bool TryAcquire(int tokens)
        {
            if (tokens <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(tokens), "Tokens must be positive");
            }

            if (tokens > _totalTokens)
            {
                throw new ArgumentOutOfRangeException(nameof(tokens), $"Cannot acquire {tokens} tokens when bucket capacity is {_totalTokens}");
            }

            lock (_stateLock)
            {
                RefillInternal();
                if (_availableTokens >= tokens)
                {
                    _availableTokens -= tokens;
                    return true;
                }

                return false;
            }
        }

        public TimeSpan TimeUntilAvailable(int tokens)
        {
            lock (_stateLock)
            {
                RefillInternal();
                var deficit = tokens - _availableTokens;
                if (deficit <= 0)
                {
                    return TimeSpan.Zero;
                }

                // Refill runs at _totalTokens per second from _lastRefillTime; after RefillInternal the
                // elapsed time since that point is always less than one token interval.
                var secondsUntilAvailable = deficit / (double)_totalTokens - (DateTime.UtcNow - _lastRefillTime).TotalSeconds;
                return TimeSpan.FromSeconds(Math.Max(0, secondsUntilAvailable));
            }
        }

        private void RefillInternal()
        {
            var now = DateTime.UtcNow;
            var timeSinceLastRefill = (now - _lastRefillTime).TotalSeconds;
            var tokensToAdd = (int)(_totalTokens * timeSinceLastRefill);

            if (tokensToAdd > 0)
            {
                _availableTokens = Math.Min(_totalTokens, _availableTokens + tokensToAdd);
                _lastRefillTime = now;
            }
        }
    }
}

public sealed class RateLimitStatus
{
    public int AvailableTokens { get; }
    public int TotalTokens { get; }
    public DateTime LastRefillTime { get; }
    public bool IsLimited { get; }

    private RateLimitStatus(int availableTokens, int totalTokens, DateTime lastRefillTime, bool isLimited)
    {
        AvailableTokens = availableTokens;
        TotalTokens = totalTokens;
        LastRefillTime = lastRefillTime;
        IsLimited = isLimited;
    }

    internal static RateLimitStatus CreateSnapshot(int availableTokens, int totalTokens, DateTime lastRefillTime, bool isLimited)
    {
        return new RateLimitStatus(
            availableTokens,
            totalTokens,
            lastRefillTime,
            isLimited
        );
    }

    internal static RateLimitStatus NotLimited { get; } = new RateLimitStatus(0, 0, DateTime.MinValue, false);

    public override string ToString() =>
        IsLimited
            ? $"Rate limited: {AvailableTokens}/{TotalTokens} tokens available"
            : $"Within limit: {AvailableTokens}/{TotalTokens} tokens available";
}
