# HttpStepActionInvoker

`IStepActionInvoker` implementation that calls a step's `ServiceUrl` over HTTP.

## API

*   **`HttpStepActionInvoker(IHttpClientFactory httpClientFactory)`**
    Throws `ArgumentNullException` if the factory is null. Clients are created per call with `CreateClient(nameof(HttpStepActionInvoker))`.
*   **`Task InvokeAsync(SagaStep step, CancellationToken ct)`**
    Sends `POST <ServiceUrl>` with a JSON body of `sagaId`, `stepId`, `stepName` and `attempt` (`SagaStep.AttemptCount`). Calls `EnsureSuccessStatusCode`, so a 4xx or 5xx response throws `HttpRequestException`. The request is not logged.

## Registration

`AddSagaOrchestrator()` calls `AddHttpClient()` and `TryAddSingleton<IStepActionInvoker, HttpStepActionInvoker>()`. To use a named or configured client, register your own `IStepActionInvoker` first.
