# IStepActionInvoker

Performs the forward action of a saga step. `StepExecutor` calls `InvokeAsync` once per attempt, inside the step's timeout. Any exception marks the attempt as failed and makes it eligible for retry.

## API

*   **`Task InvokeAsync(SagaStep step, CancellationToken ct)`**
    Runs the forward action for one attempt. `step.AttemptCount` already includes the current attempt. `ct` is cancelled on timeout or when the caller cancels the saga; a resulting `OperationCanceledException` is treated as a timeout. Throw to fail the attempt.

## Implementations

*   **`HttpStepActionInvoker`**: POSTs `{ sagaId, stepId, stepName, attempt }` as JSON to `step.ServiceUrl`. Throws `HttpRequestException` on a non-success status code and `InvalidOperationException` if `ServiceUrl` is not an absolute http(s) URI.
*   **`NoOpStepActionInvoker`**: Completes immediately. Used by the `StepExecutor` constructor that takes no invoker.

See the README section "Step actions and plugging a custom invoker" for registration examples.
