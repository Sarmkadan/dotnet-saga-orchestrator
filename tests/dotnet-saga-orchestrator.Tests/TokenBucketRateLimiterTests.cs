using System;
using System.Diagnostics;
using System.Threading.Tasks;
using Xunit;
using FluentAssertions;
using SagaOrchestrator.Infrastructure.RateLimiting;

namespace SagaOrchestrator.Tests;

public class TokenBucketRateLimiterTests
{
    [Fact]
    public async Task AllowAsync_ThenWaitAsync_KeepsBucketCapacity()
    {
        // Arrange
        var limiter = new TokenBucketRateLimiter();
        const string key = "orders-api";
        await limiter.AllowAsync(key, 5);

        // Act
        var acquired = await limiter.WaitAsync(key, 2, TimeSpan.FromSeconds(1));
        var status = await limiter.GetStatusAsync(key);

        // Assert
        acquired.Should().BeTrue();
        status.TotalTokens.Should().Be(5);
    }

    [Fact]
    public async Task WaitAsync_WithRequestsPerSecond_CreatesBucketWithThatCapacity()
    {
        // Arrange
        var limiter = new TokenBucketRateLimiter();
        const string key = "batch-worker";

        // Act
        var acquired = await limiter.WaitAsync(key, 1, 7, TimeSpan.FromSeconds(1));
        var status = await limiter.GetStatusAsync(key);

        // Assert
        acquired.Should().BeTrue();
        status.TotalTokens.Should().Be(7);
    }

    [Fact]
    public async Task WaitAsync_WithRequestsPerSecond_KeepsCapacityOfExistingBucket()
    {
        // Arrange
        var limiter = new TokenBucketRateLimiter();
        const string key = "orders-api";
        await limiter.AllowAsync(key, 5);

        // Act
        await limiter.WaitAsync(key, 1, 50, TimeSpan.FromSeconds(1));
        var status = await limiter.GetStatusAsync(key);

        // Assert
        status.TotalTokens.Should().Be(5);
    }

    [Fact]
    public async Task WaitAsync_UnknownKeyWithoutRate_ThrowsInvalidOperationException()
    {
        // Arrange
        var limiter = new TokenBucketRateLimiter();

        // Act
        Func<Task> act = () => limiter.WaitAsync("missing-key", 1, TimeSpan.FromSeconds(1));

        // Assert
        await Assert.ThrowsAsync<InvalidOperationException>(act);
    }

    [Fact]
    public async Task WaitAsync_PermitsExceedCapacity_ReturnsFalsePromptly()
    {
        // Arrange
        var limiter = new TokenBucketRateLimiter();
        const string key = "orders-api";
        await limiter.AllowAsync(key, 2);
        var stopwatch = Stopwatch.StartNew();

        // Act
        var acquired = await limiter.WaitAsync(key, 5, TimeSpan.FromSeconds(10));
        stopwatch.Stop();

        // Assert
        acquired.Should().BeFalse();
        stopwatch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(1));
    }

    [Fact]
    public async Task WaitAsync_WithRequestsPerSecond_PermitsExceedCapacity_ReturnsFalsePromptly()
    {
        // Arrange
        var limiter = new TokenBucketRateLimiter();
        var stopwatch = Stopwatch.StartNew();

        // Act
        var acquired = await limiter.WaitAsync("batch-worker", 5, 2, TimeSpan.FromSeconds(10));
        stopwatch.Stop();

        // Assert
        acquired.Should().BeFalse();
        stopwatch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(1));
    }

    [Fact]
    public async Task WaitAsync_AfterBucketDrained_SucceedsOnceRefilled()
    {
        // Arrange
        var limiter = new TokenBucketRateLimiter();
        const string key = "orders-api";
        for (var i = 0; i < 10; i++)
        {
            (await limiter.AllowAsync(key, 10)).Should().BeTrue();
        }

        (await limiter.AllowAsync(key, 10)).Should().BeFalse();

        // Act
        var acquired = await limiter.WaitAsync(key, 1, TimeSpan.FromSeconds(2));

        // Assert
        acquired.Should().BeTrue();
    }

    [Fact]
    public async Task WaitAsync_InsufficientTokensBeforeTimeout_ReturnsFalse()
    {
        // Arrange
        var limiter = new TokenBucketRateLimiter();
        const string key = "slow-api";
        await limiter.AllowAsync(key, 1);

        // Act: one token refills per second, so 50 ms is not enough.
        var acquired = await limiter.WaitAsync(key, 1, TimeSpan.FromMilliseconds(50));

        // Assert
        acquired.Should().BeFalse();
    }
}
