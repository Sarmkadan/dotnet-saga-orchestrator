# NoOpStepActionInvoker

`IStepActionInvoker` implementation that does nothing and always succeeds. `StepExecutor`'s constructor without an invoker argument uses it, so steps complete without contacting their `ServiceUrl`. Use it in tests or in saga flows where the step action is handled elsewhere.

## API

*   **`Task InvokeAsync(SagaStep step, CancellationToken ct)`**
    Returns `Task.CompletedTask`. Arguments are ignored.
