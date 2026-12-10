# Aggregate decisions and persistence

Use `Uuid.CreateVersion4()` for a new random identity, or `Uuid.CreateVersion5(namespaceId, name)`
when the same name must produce the same identity. `Uuid` supplies consistent UUID semantics and
deterministic version-5 generation that the target BCL API does not provide. It implements `ISpanParsable<Uuid>`,
`ISpanFormattable`, and `IComparable<Uuid>` by following the wrapped `Guid` behavior, so generic
binding and allocation-conscious formatting do not require an adapter. Portia orders events
using stream positions and aggregate versions; UUIDs do not define event order.

Construct the aggregate with an explicit identity and stream address. The
[Accounts aggregate](../example/src/Acme.Accounts.Core/Features/Accounts/Aggregates/Account.cs)
uses the tenant as the realm, `ledger` as the area, and the account ID as the resource.
The transaction uses its own resource in the same ledger area.
Each `On<TEvent>` handler applies a recorded fact deterministically during replay.
`PORTIA108` warns about explicit throws and `Result`-returning calls in registered handler bodies.

A rejection is one expression: `RequestError.Validation`, `NotFound`, `Conflict`, `Forbidden`, and
`Unauthorized` build an error of that kind, and a `RequestError` converts implicitly to `Result` and
`Result<T>`. A value converts implicitly to `Result<T>`, so a query handler returns the value itself
on success and the error on failure.

## Bound the aggregate's work

Portia hydrates aggregates by replaying their streams. Keep that work bounded through the business
identity and lifecycle. In Accounts, `Account` records ownership once. `Transaction` records one
debit or credit under its own ID. As postings accumulate, the account stream still contains its
single opening and each transaction stream contains at most one posting. That bound keeps replay
cheap with Portia's full-stream hydration. [Snapshot design decision](design-decisions.md#aggregates-stay-bounded-snapshots-are-not-supported)
[Account aggregate](../example/src/Acme.Accounts.Core/Features/Accounts/Aggregates/Account.cs) ·
[Transaction aggregate](../example/src/Acme.Accounts.Core/Features/Transactions/Aggregates/Transaction.cs)

The balance projector adds signed posting amounts and commits the balance with its checkpoint.
The projection serves reads and provides advisory evidence. The transaction aggregate owns posting
identity, amount validation, and replay of the same posting. [Account projector](../example/src/Acme.Accounts.Core/Features/Accounts/Projectors/AccountProjector.cs)

## Execute a decision

Configure persistence in [shared application setup](application-setup.md). Use
`IAggregateExecutor` to hydrate an aggregate, run its decision, and carry out one commit
or discard policy. The transaction posting service uses this shape once admission has succeeded.
[Transaction posting](../example/src/Acme.Accounts.Core/Features/Transactions/Execution/TransactionPosting.cs)

```csharp
aggregates.ExecuteAsync(transaction,
    current => AggregateOutcome.CommitOnSuccess(current.Post(request.AccountId, signedAmount, actor)),
    context, ct);
```

`AggregateOutcome.CommitOnSuccess(result)` covers the usual decision. Use
`AggregateOutcome.Commit(result)` or `AggregateOutcome.Discard(result)` when the recorded
outcome and the result returned to the caller require different policies.

During `ExecuteAsync`, Portia captures actor, cause, correlation, execution ID, and trace once.
Each raised fact sees that attribution in `Apply` and on replay. The default metadata factory takes
the UTC occurrence time from the application's `TimeProvider` when each fact is raised. A constructor
with only the aggregate's identity is enough for both handler execution and read-only hydration.

The result and the disposition remain independent, so all four combinations are valid: commit a
successful change, commit a denied operation's audit, discard an idempotent no-op, or discard a
rejected input. Committing when nothing is pending writes nothing. A commit failure — including an
optimistic-concurrency conflict — propagates instead of the proposed result, and is never retried.
Discard and callback exceptions clear pending records. If the instance had recorded any, Portia
refuses further use of it. A failed append retains the attributed pending records for reconciliation.
Two durability boundaries are two executions. Guards and authorizers take `IAggregateReader`, which hydrates but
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

### Return the owning aggregate's revision

If an application chooses the aggregate's state-event version as its write token, capture
`context.Trigger.Metadata.AggregateVersion` from the root's state-changing events. The
projector's `context.Source.Stream` identifies the concrete source. Track the latest revision
for that root within the selected tenant and projection, and return it along with child rows.
A change to line 2 of an order can advance the order from revision 1 to 2 while line 1 stays
unchanged. A response for line 1 still carries revision 2 because a write acts on the order.
Keep the revision, rows, and projection checkpoint in the same batch, and read the row and
its revision together. Audit records, physical offsets, and projection checkpoints serve
other purposes and should not advance this token.

Authorize the request, apply the application's exact-retry rules, and compare the supplied
version with the hydrated aggregate inside the write operation. A projection can lag and the
stream can advance after that comparison, so the aggregate decision and the event store's
append check still apply. If the application exposes a business revision that advances on a
specific subset of changes, project and validate that revision according to its own rules.
[Runnable child-row example](../test/Portia.Testing.Tests/Testing/ProjectedAggregateRevisionTests.cs) ·
[Request identity and retry](request-identities.md)

### Resolve append conflicts and unknown commits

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
