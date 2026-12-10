#nullable enable

using System.Net;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using SagaOrchestrator.Core.Utilities;
using SagaOrchestrator.Infrastructure.Events;
using SagaOrchestrator.Infrastructure.Integration;
using SagaOrchestrator.Infrastructure.Resilience;
using Xunit;

namespace SagaOrchestrator.Tests;

/// <summary>
/// Unit tests for <see cref="WebhookHandler.SendWebhookAsync{T}(string, T)"/> covering retry on
/// HTTP failures and HttpClient timeouts, caller cancellation, final failure reporting, and
/// disposal of every response returned by the transport.
/// </summary>
public class WebhookHandlerTests : IDisposable
{
    private const string TestUrl = "https://hooks.example.test/saga";

    private readonly ScriptedHttpMessageHandler _handler = new();
    private readonly HttpClient _httpClient;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly WebhookHandler _sut;

    public WebhookHandlerTests()
    {
        _httpClient = new HttpClient(_handler, disposeHandler: false);

        // Create a real IHttpClientFactory using the BCL implementation with PolicyHttpMessageHandler
        var services = new ServiceCollection();
        services.AddSingleton<ICircuitBreaker>(new CircuitBreaker());
        services.AddTransient<SagaOrchestrator.Infrastructure.Resilience.PolicyHttpMessageHandler>(sp =>
        {
            var circuitBreaker = sp.GetRequiredService<ICircuitBreaker>();
            var retryPolicy = new RetryPolicy(maxRetries: 3, initialDelayMs: 200, backoffMultiplier: 2.0, maxDelayMs: 10_000, useJitter: true);
            return new SagaOrchestrator.Infrastructure.Resilience.PolicyHttpMessageHandler(circuitBreaker, retryPolicy);
        });
        services.AddHttpClient("webhook")
            .ConfigurePrimaryHttpMessageHandler(() => _handler)
            .AddHttpMessageHandler<SagaOrchestrator.Infrastructure.Resilience.PolicyHttpMessageHandler>();
        var provider = services.BuildServiceProvider();
        _httpClientFactory = provider.GetRequiredService<IHttpClientFactory>();

        _sut = new WebhookHandler(
            _httpClientFactory,
            Substitute.For<IEventBus>(),
            NullLogger<WebhookHandler>.Instance);
    }

    public void Dispose()
    {
        _httpClient.Dispose();
        _handler.Dispose();
    }

    [Fact]
    public async Task SendWebhookAsync_RetriesServerErrorsAndSucceedsOnThirdAttempt()
    {
        _handler.Enqueue(_ => Respond(HttpStatusCode.InternalServerError));
        _handler.Enqueue(_ => Respond(HttpStatusCode.InternalServerError));
        _handler.Enqueue(_ => Respond(HttpStatusCode.OK));

        await _sut.SendWebhookAsync(TestUrl, new WebhookTestEvent());

        _handler.CallCount.Should().Be(3);
    }

    [Fact]
    public async Task SendWebhookAsync_RetriesHttpClientTimeoutAndSucceeds()
    {
        _handler.Enqueue(_ => throw new TaskCanceledException("timeout", new TimeoutException()));
        _handler.Enqueue(_ => Respond(HttpStatusCode.OK));

        await _sut.SendWebhookAsync(TestUrl, new WebhookTestEvent());

        _handler.CallCount.Should().Be(2);
    }

    [Fact]
    public async Task SendWebhookAsync_CallerCancellationDuringRetryDelay_StopsWithoutFurtherAttempts()
    {
        using var cts = new CancellationTokenSource();
        _handler.Enqueue(_ =>
        {
            cts.Cancel();
            return Respond(HttpStatusCode.InternalServerError);
        });

        var act = () => _sut.SendWebhookAsync(TestUrl, new WebhookTestEvent(), cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        _handler.CallCount.Should().Be(1);
    }

    [Fact]
    public async Task SendWebhookAsync_DisposesEveryResponseReturnedByTransport()
    {
        var contents = new List<TrackingHttpContent>();
        for (int i = 0; i < 2; i++)
        {
            _handler.Enqueue(_ => RespondTracked(HttpStatusCode.InternalServerError, contents));
        }
        _handler.Enqueue(_ => RespondTracked(HttpStatusCode.OK, contents));

        await _sut.SendWebhookAsync(TestUrl, new WebhookTestEvent());

        contents.Should().HaveCount(3);
        contents.Should().OnlyContain(c => c.IsDisposed);
    }

    [Fact]
    public async Task SendWebhookAsync_PersistentServerErrors_ThrowsHttpRequestExceptionAfterThreeRetries()
    {
        // MaxRetries = 3 means 4 total attempts (1 initial + 3 retries)
        for (int i = 0; i < 4; i++)
        {
            _handler.Enqueue(_ => Respond(HttpStatusCode.InternalServerError));
        }

        var act = () => _sut.SendWebhookAsync(TestUrl, new WebhookTestEvent());

        await act.Should().ThrowAsync<HttpRequestException>();
        _handler.CallCount.Should().Be(4);
    }

    private static HttpResponseMessage Respond(HttpStatusCode statusCode)
        => new(statusCode);

    private static HttpResponseMessage RespondTracked(HttpStatusCode statusCode, List<TrackingHttpContent> contents)
    {
        var content = new TrackingHttpContent();
        contents.Add(content);
        return new HttpResponseMessage(statusCode) { Content = content };
    }

    private sealed class WebhookTestEvent : DomainEvent
    {
    }

    private sealed class ScriptedHttpMessageHandler : HttpMessageHandler
    {
        private readonly Queue<Func<HttpRequestMessage, HttpResponseMessage>> _script = new();

        public int CallCount { get; private set; }

        public void Enqueue(Func<HttpRequestMessage, HttpResponseMessage> step) => _script.Enqueue(step);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            CallCount++;
            if (_script.Count == 0)
            {
                throw new InvalidOperationException("Unexpected webhook request: no scripted response left.");
            }

            var step = _script.Dequeue();
            return Task.FromResult(step(request));
        }
    }

    private sealed class TrackingHttpContent : HttpContent
    {
        public bool IsDisposed { get; private set; }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context)
            => Task.CompletedTask;

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return true;
        }

        protected override void Dispose(bool disposing)
        {
            IsDisposed = true;
            base.Dispose(disposing);
        }
    }
}
