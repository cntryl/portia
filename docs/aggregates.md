# Aggregate decisions and persistence

Use `Uuid.CreateVersion4()` for a new random identity, or `Uuid.CreateVersion5(namespaceId, name)`
when the same name must produce the same identity. `Uuid` supplies consistent UUID semantics and
deterministic version-5 generation that the target BCL API does not provide. It implements `ISpanParsable<Uuid>`,
`ISpanFormattable`, and `IComparable<Uuid>` by following the wrapped `Guid` behavior, so generic
binding and allocation-conscious formatting do not require an adapter. Portia orders events
using stream positions and aggregate versions; UUIDs do not define event order.

Construct the aggregate with an explicit identity and stream address. The
[Accounts aggregate](../example/src/Portia.Accounts.Core/Accounts/Account.cs)
uses the tenant as the realm, `accounts` as the area, and the account ID as the
resource. Its `Deposit` method evaluates business rules before it raises a fact.
Each `On<TEvent>` handler applies a recorded fact deterministically during replay.
`PORTIA108` warns about explicit throws and `Result`-returning calls in registered handler bodies.

A rejection is one expression: `RequestError.Validation`, `NotFound`, `Conflict`, `Forbidden`, and
`Unauthorized` build an error of that kind, and a `RequestError` converts implicitly to `Result` and
`Result<T>`. A value converts implicitly to `Result<T>`, so a query handler returns the value itself
on success and the error on failure.

## Execute a decision

Configure persistence in [shared application setup](application-setup.md). Use
`IAggregateExecutor` to hydrate an aggregate, run its decision, and carry out one commit
or discard policy. The [Accounts command repository](../example/src/Portia.Accounts.Core/Accounts/AccountRepositories.cs)
uses this shape for a deposit.

```csharp
aggregates.ExecuteAsync(new Account(request.Tenant, request.AccountId),
    account => AggregateOutcome.CommitOnSuccess(account.Deposit(request.AmountCents)),
    context, ct);
```

`AggregateOutcome.CommitOnSuccess(result)` covers the usual decision. Use
`AggregateOutcome.Commit(result)` or `AggregateOutcome.Discard(result)` when the recorded
outcome and the result returned to the caller require different policies.

The result and the disposition remain independent, so all four combinations are valid: commit a
successful change, commit a denied operation's audit, discard an idempotent no-op, or discard a
rejected input. Committing when nothing is pending writes nothing. A commit failure — including an
optimistic-concurrency conflict — propagates instead of the proposed result, and is never retried.
After a discard the instance's pending records are cleared; if it had recorded any, its in-memory
state no longer matches its stream, so Portia refuses further use of that instance. Two durability
boundaries are two executions. Guards and authorizers take `IAggregateReader`, which hydrates but
cannot persist.

## Read an aggregate directly

Use `IAggregateReader.HydrateAsync` for read-only consumers. An application with explicit
persistence orchestration can hydrate and save through `IAggregateReader` and `IAggregateWriter`.
Call `SaveAsync` only after making the commit decision.

The same instance can be hydrated again later. Reads start at its committed stream
position and apply only newer raised events. A missing stream leaves it unchanged.
Save pending changes before refreshing; do not mutate the instance during hydration.
An exception from `Apply` discards the instance, including a missing handler or a custom override.
Further hydration, raising, auditing, and saving reject it; recover by constructing a fresh aggregate.
Complete-history validation runs before `Apply`, and validation failures remain retryable.
No aggregate factory or aggregate registration is required. Constructor dependencies
are passed by the application. See the
[shared API and worker setup](application-setup.md) for two deployments
using one application configuration.

## Record changes and audits

A pending save contains raised events **or** audits. Raising applies state and
advances `Version` immediately. Auditing applies no state. Raised events append to
the aggregate's stable stream using `CommittedStreamPosition` for OCC. An audit
batch appends to a fresh UUIDv4 session stream in the same realm/area, retaining the
aggregate identity and state version in metadata. It cannot compete with a command
on the aggregate stream. A failed save retains pending events and its audit session
identity; a successful save clears pending changes. A new audit batch gets a new
session UUID. An audit before the first raised event leaves aggregate loading absent.

## Handle concurrent writes

Do not emit or save concurrently on one aggregate instance. An OCC conflict throws
`EventStreamConcurrencyException`; Portia does not rerun business commands.
Generated HTTP and MCP ingress treat that commit-time exception as a safe, transient conflict:
HTTP returns 409 and MCP returns its structured `Conflict` result, both with a fixed message that
does not disclose stream addresses or storage errors. Clients should reload before deciding whether
to retry. When a caller needs the current aggregate version or revision, the application may catch
the exception in its handler, reload a fresh authorized aggregate, and return a transient
`RequestErrorKind.Conflict` with those application-safe details. It must not rerun the original
business command automatically or copy the event-store exception text into the response.

If the event store cannot confirm an attempted commit, it throws
`EventStreamCommitUnknownException`. Generated HTTP endpoints return `500` with the problem type
`urn:portia:problem:commit-outcome-unknown`. An MCP tool returns `CommitOutcomeUnknown` in
`_meta["portia/error"].kind`. The original operation may have committed. Reconcile it using its
original business operation ID. Repeat the same request only when the application recognizes exact
retries, as Accounts does with its deposit ID.
