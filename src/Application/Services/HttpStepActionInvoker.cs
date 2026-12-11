#nullable enable
// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

using System;
using System.Net.Http;
using System.Net.Http.Json;
using System.Threading;
using System.Threading.Tasks;
using SagaOrchestrator.Core.Domain.Models;

namespace SagaOrchestrator.Application.Services;

/// <summary>
/// <see cref="IStepActionInvoker"/> that POSTs a JSON body to <see cref="SagaStep.ServiceUrl"/>.
/// The body contains <c>sagaId</c>, <c>stepId</c>, <c>stepName</c> and <c>attempt</c>.
/// </summary>
public sealed class HttpStepActionInvoker : IStepActionInvoker
{
    private readonly IHttpClientFactory _httpClientFactory;

    /// <summary>
    /// Initializes a new instance of the <see cref="HttpStepActionInvoker"/> class.
    /// </summary>
    /// <param name="httpClientFactory">Factory used to create the client for each step call.</param>
    public HttpStepActionInvoker(IHttpClientFactory httpClientFactory)
    {
        _httpClientFactory = httpClientFactory ?? throw new ArgumentNullException(nameof(httpClientFactory));
    }

    /// <summary>
    /// POSTs the step's identifiers and attempt number to <see cref="SagaStep.ServiceUrl"/>.
    /// </summary>
    /// <param name="step">The step being executed.</param>
    /// <param name="ct">Cancels the request; an OperationCanceledException is reported as a timeout by the executor.</param>
    /// <returns>A task that completes when the endpoint returns a success status code.</returns>
    /// <exception cref="InvalidOperationException"><see cref="SagaStep.ServiceUrl"/> is not an absolute http or https URI.</exception>
    /// <exception cref="HttpRequestException">The endpoint returned a non-success status code or the request failed.</exception>
    public async Task InvokeAsync(SagaStep step, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(step);

        if (!Uri.TryCreate(step.ServiceUrl, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            throw new InvalidOperationException($"Step {step.Id} does not have an absolute http(s) ServiceUrl.");

        var body = new
        {
            sagaId = step.SagaId,
            stepId = step.Id,
            stepName = step.Name,
            attempt = step.AttemptCount
        };

        var client = _httpClientFactory.CreateClient(nameof(HttpStepActionInvoker));
        using var response = await client.PostAsJsonAsync(uri, body, ct);
        response.EnsureSuccessStatusCode();
    }
}
