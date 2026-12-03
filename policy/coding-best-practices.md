# Coding Best Practices

This document describes some typical programming pitfalls and best practices
related to C# and .NET.  It will grow and change as we encounter new situations
and the codebase evolves.

## Correctness & Business Logic

- Validate if the code adheres to what it is supposed to do. Compare the
  implementation with the specification and ask questions, to get clarity.
- Employ `Debug.Assert()` statements to validate program state, but never
  rely on them to control program flow.  For example, `Debug.Assert()` must
  never be used to validate input.

## Memory / Resource Management

- C# – Rent large buffers from ArrayPool&lt;T&gt; and return them promptly to
  cut down on heap allocations and improve throughput. Have the buffers been
  returned to the pool?  Will they be returned if an exception is thrown?
- Prefer Span&lt;T&gt; for stack allocated buffers.
- Double check the depth of the call stack if using async/await. Stack depth of
  unwinding async/await state-machines of more than 3 calls can cause
  performance issues.
- Resource cleanup Dispose(), Close(), or the equivalent to release files,
  sockets, database connections, and other external resources.

## Error Handling & Reliability  

- Prefer return values to throwing exceptions.  Returns are strongly typed and
  checked by the compiler.  Consider patterns like
  `bool TryXYZ(..., out Result result)` instead of `Result XYZ(...)`.
- Exceptions should be reserved for exceptional circumstances, like constructor
  failure or out-of-memory, where the calling code stands little chance of
  recovering.  Routine, expected error conditions should not be expressed as
  exceptions.
- Document all exceptions that may be thrown from an API.
- Do not let undocumented exceptions escape from an API.
- Be permissive with what you accept, and strict with what you produce.
- Consider Constrained Execution Regions for .NET Framework implementations.
- Never use `catch (Exception)` or a bare `catch` that swallows the exception
  or converts it into a default value.
- Catch only the specific exception types the called API documents, and only
  where the code can recover.  Before adding a `try`/`catch`, name what can
  actually throw; if nothing can, do not add it.
- The exception is a documented recovery boundary around code whose exception
  types cannot be enumerated, such as user callbacks.  There, use an exception
  filter that excludes fatal exceptions (for example
  `ADP.IsCatchableExceptionType`), and trace what was caught.
- Best-effort and diagnostic code must not hide fatal exceptions.

## Type Safety

- Keep strong types end to end.  On .NET, do not round-trip a BCL type such as
  `SslProtocols` or `TlsCipherSuite` through `int` or another primitive inside
  the driver.  When a type is missing on .NET Framework, confine the primitive
  and its conversion to that `#if NETFRAMEWORK` branch.  Where a public API or
  interop contract requires a primitive, convert once at that boundary and keep
  the strong type everywhere else.
- Declare parameters with the most specific type the caller must supply (for
  example `SslStream`, not `object`).  The caller performs any runtime type
  check.
- Use the narrowest type for the domain, including in test data (for example
  `ushort` for 16-bit protocol values).

## Design and State

- Give each fact exactly one authoritative source.  Do not store a second copy
  of a value that another component reports authoritatively, or reconcile
  copies with precedence rules.
- Keep data holders (accumulators, snapshots, DTOs) simple: settable
  properties, a reset, and a snapshot method.  Rules about when to set a value
  belong where the value becomes known.
- When a value can be observed more than once, apply one rule (for example,
  latest wins) to every field.  Do not mix first-wins and latest-wins.
- Use `null` for "not yet known" rather than an empty object with an
  `IsEmpty` check.  Do not keep in-progress and completed copies unless both
  are read.
- Record a value as soon as it is known, and never erase a value that is still
  correct because a later step failed.
- Check each precondition once, in one documented place.  Downstream code
  relies on that invariant instead of repeating the check.
- Let the sole consumer of an object create and own it.  Do not add a global
  singleton or shared static state for it; a constructor used only by tests is
  documented as such.
- Do not add versioning, size headers, or compatibility paths for formats or
  versions that have never shipped.  A changed native interop layout gets a new
  export rather than a versioned struct.

## Async, Concurrency & Thread Safety (if applicable)

- Avoid calling Task.Result, Task.Wait() or Task.GetAwaiter().GetResult(). If
  needed, exercise extreme caution. These can cause deadlocks.
- When awaiting a task with the await keyword, always use
  Task.ConfigureAwait(false) so that the task continuation may run on any thread
  rather than marshalling back to the original calling thread.

## Backward Compatibility

- Someone will always depend on your undocumented behaviour.  It is just as much
  an API promise as explicitly documented behaviour.
- Use language features to deprecate/obsolete APIs, and to issue warnings for
  notable upcoming breaking changes.

## Security Considerations

- Never log passwords, secrets, or connection strings with credentials.
- Validate inputs to avoid SQL injection, even on metadata calls.
- Are there any user inputs going into SQL or shell commands directly?
- Are secrets being logged or exposed in stack traces?
- Are TLS/certificate settings handled safely and explicitly?
- Are we sending unbounded data streams to server prior to authentication e.g.
  in feature extensions?

## Performance & Scalability  

- For major features or large PRs, always run the internal performance
  benchmarks or performance testsuite to determine if the new changes are
  causing any performance degradation.

## Observability (Logging / Tracing / Metrics)  

- Error messages should contain enough context to understand the state of the
  program and find the source code responsible for emitting it.
- Instrument changes for metrics/tracing/logging to aid future field diagnosis,
  debugging, and app behaviour analysis.

## Unit Tests / Integration

- Have you added unit tests and integration tests?
- Unit tests should not depend on external resources.  Code under unit test
  should permit mocked resources to be provided/injected.
- Avoid tests that rely on timing.

## Configuration & Feature Flags  

- Is the change considered a breaking change? If breaking change is not
  avoidable, has a Configuration/Feature flag been introduced for customers to
  revert to old behavior?

## Code Coverage expectations

- Ideally these expectations  should be codified into scanning tool
  configuration that lives in the repo.
- Specific metrics will be chosen based on realistic analysis of existing
  coverage and will be re-evaluated as testing matures.

## Pipeline runs

- Is the CI passing? If not, then have you looked at the failures, and found the
  cause for failures?
