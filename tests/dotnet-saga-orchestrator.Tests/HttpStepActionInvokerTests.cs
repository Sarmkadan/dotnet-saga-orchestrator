#nullable enable
// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

using System;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using SagaOrchestrator.Application.Services;
using SagaOrchestrator.Configuration;
using SagaOrchestrator.Core.Domain.Models;
using SagaOrchestrator.Data.Repositories;
using Xunit;

namespace SagaOrchestrator.Tests;

/// <summary>
/// Tests for <see cref="HttpStepActionInvoker"/> and for the way <see cref="StepExecutor"/> delegates its
/// step action to an <see cref="IStepActionInvoker"/>. A stub <see cref="HttpMessageHandler"/> records the request
/// and returns a fixed status code, so no network traffic is generated.
/// </summary>
public class HttpStepActionInvokerTests
{
    private const string ServiceUrl = "https://inventory.example.test/steps/reserve";

    /// <summary>
    /// Handler that records the last request and its body, then answers with a fixed status code.
    /// </summary>
    private sealed class StubHttpMessageHandler(HttpStatusCode statusCode) : HttpMessageHandler
    {
        public HttpRequestMessage? Request { get; private set; }

        public string? Body { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Request = request;
            Body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            return new HttpResponseMessage(statusCode);
        }
    }

    /// <summary>
    /// Factory that hands out clients backed by the stub handler.
    /// </summary>
    private sealed class StubHttpClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    /// <summary>
    /// Step executor that exposes the protected <c>ExecuteStepActionAsync</c> so tests can call it directly.
    /// </summary>
    private sealed class StepActionProbe(IStepActionInvoker invoker)
        : StepExecutor(
            Substitute.For<ISagaStepRepository>(),
            NullLogger<StepExecutor>.Instance,
            Options.Create(new SagaOptions()),
            invoker)
    {
        public Task Invoke(SagaStep step, CancellationToken ct) => ExecuteStepActionAsync(step, ct);
    }

    private static SagaStep CreateStep() => new()
    {
        Id = "step_42",
        SagaId = "saga_7",
        Name = "Reserve stock",
        ServiceUrl = ServiceUrl,
        AttemptCount = 2
    };

    /// <summary>
    /// The invoker must POST to the step's ServiceUrl with the saga id, step id, step name and attempt number.
    /// </summary>
    [Fact]
    public async Task InvokeAsync_PostsStepIdentityToServiceUrl()
    {
        var handler = new StubHttpMessageHandler(HttpStatusCode.OK);
        var sut = new HttpStepActionInvoker(new StubHttpClientFactory(handler));

        await sut.InvokeAsync(CreateStep(), CancellationToken.None);

        handler.Request.Should().NotBeNull();
        handler.Request!.Method.Should().Be(HttpMethod.Post);
        handler.Request.RequestUri.Should().Be(new Uri(ServiceUrl));

        using var document = JsonDocument.Parse(handler.Body!);
        var root = document.RootElement;
        root.GetProperty("sagaId").GetString().Should().Be("saga_7");
        root.GetProperty("stepId").GetString().Should().Be("step_42");
        root.GetProperty("stepName").GetString().Should().Be("Reserve stock");
        root.GetProperty("attempt").GetInt32().Should().Be(2);
    }

    /// <summary>
    /// A non-success status code from the endpoint must surface as an HttpRequestException.
    /// </summary>
    [Fact]
    public async Task InvokeAsync_ThrowsHttpRequestException_WhenEndpointReturns500()
    {
        var handler = new StubHttpMessageHandler(HttpStatusCode.InternalServerError);
        var sut = new HttpStepActionInvoker(new StubHttpClientFactory(handler));

        var act = () => sut.InvokeAsync(CreateStep(), CancellationToken.None);

        await act.Should().ThrowAsync<HttpRequestException>();
    }

    /// <summary>
    /// A relative ServiceUrl cannot be called and must be rejected before any request is sent.
    /// </summary>
    [Fact]
    public async Task InvokeAsync_ThrowsInvalidOperationException_WhenServiceUrlIsNotAbsolute()
    {
        var handler = new StubHttpMessageHandler(HttpStatusCode.OK);
        var sut = new HttpStepActionInvoker(new StubHttpClientFactory(handler));
        var step = CreateStep();
        step.ServiceUrl = "/relative/path";

        var act = () => sut.InvokeAsync(step, CancellationToken.None);

        await act.Should().ThrowAsync<InvalidOperationException>();
        handler.Request.Should().BeNull();
    }

    /// <summary>
    /// When the endpoint returns 500, the step executor's action fails with an exception, which is what makes
    /// the executor retry or fail the step.
    /// </summary>
    [Fact]
    public async Task ExecuteStepActionAsync_ThrowsWhenEndpointReturns500()
    {
        var handler = new StubHttpMessageHandler(HttpStatusCode.InternalServerError);
        var invoker = new HttpStepActionInvoker(new StubHttpClientFactory(handler));
        var probe = new StepActionProbe(invoker);

        var act = () => probe.Invoke(CreateStep(), CancellationToken.None);

        await act.Should().ThrowAsync<HttpRequestException>();
    }

    /// <summary>
    /// The existing three-argument constructor must keep the step action as a no-op: no request is sent.
    /// </summary>
    [Fact]
    public async Task ExecuteStepActionAsync_WithDefaultConstructor_DoesNotSendRequests()
    {
        var handler = new StubHttpMessageHandler(HttpStatusCode.InternalServerError);
        var executor = new StepActionProbeWithoutInvoker();

        var act = () => executor.Invoke(CreateStep(), CancellationToken.None);

        await act.Should().NotThrowAsync();
        handler.Request.Should().BeNull();
    }

    /// <summary>
    /// Step executor built with the three-argument constructor, exposing the protected action for testing.
    /// </summary>
    private sealed class StepActionProbeWithoutInvoker()
        : StepExecutor(
            Substitute.For<ISagaStepRepository>(),
            NullLogger<StepExecutor>.Instance,
            Options.Create(new SagaOptions()))
    {
        public Task Invoke(SagaStep step, CancellationToken ct) => ExecuteStepActionAsync(step, ct);
    }
}
