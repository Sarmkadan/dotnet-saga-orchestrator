#nullable enable

using System.Net;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using SagaOrchestrator.Infrastructure.Events;
using SagaOrchestrator.Infrastructure.Integration;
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
    private readonly WebhookHandler _sut;

    public WebhookHandlerTests()
    {
        _httpClient = new HttpClient(_handler, disposeHandler: false);
        _sut = new WebhookHandler(
            new StubHttpClientFactory(_httpClient),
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
    public async Task SendWebhookAsync_PersistentServerErrors_ThrowsHttpRequestExceptionAfterThreeAttempts()
    {
        for (int i = 0; i < 3; i++)
        {
            _handler.Enqueue(_ => Respond(HttpStatusCode.InternalServerError));
        }

        var act = () => _sut.SendWebhookAsync(TestUrl, new WebhookTestEvent());

        await act.Should().ThrowAsync<HttpRequestException>();
        _handler.CallCount.Should().Be(3);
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

    private sealed class StubHttpClientFactory : IHttpClientFactory
    {
        private readonly HttpClient _client;

        public StubHttpClientFactory(HttpClient client)
        {
            _client = client;
        }

        public HttpClient CreateClient(string name) => _client;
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
