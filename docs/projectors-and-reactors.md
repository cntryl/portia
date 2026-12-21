# Projectors and reactors

A projector or reactor is a class that implements typed handler interfaces and takes its
dependencies through its constructor. A projector depends on an application port; a store adapter
implements that port and the contract Portia needs to manage progress.

| Component | Handler interface | Progress |
|---|---|---|
| Projector | `IProjectorHandler<TEvent>` for ordered single events, `IBatchProjectorHandler<TEvent>` for contiguous groups | One checkpoint and atomic commit per bounded batch |
| Reactor | `IReactorHandler<TEvent>` for single events, `IBatchReactorHandler<TEvent>` for contiguous groups | Checkpoint after all reactions in the unit succeed |

Projectors always process batches. Register each workload with `AddProjector<TProjector, TWritePort>(identity)` or
`AddReactor<T>(name, pattern)` in the feature's `PortiaExtensions.cs` in Core.

## Projectors are pure

A projector's writes and its checkpoint commit in one transaction, so anything it does outside
that transaction happens again on every failed commit and every rebuild. A projector reads events
and writes its own projection; nothing else. Sending a command, calling an HTTP API, publishing a
notice, or enqueuing work belongs in a reactor, which exists precisely because those effects
cannot share the projection's transaction. `PORTIA100` warns when a projector takes a known effect
dependency. It recognizes known Portia, HTTP, mail, Stripe, EF Core, and generated gRPC types,
as well as ADO.NET connections and data sources and the Fitz KV client. The check follows base
types and implemented interfaces. Application-defined gateways still need review.
`PORTIA101` likewise warns about known DI
service-location dependencies and semantic `ActivatorUtilities` calls. `PORTIA112` warns when a projector, reactor, or request handler
takes a concrete projection store class rather than an application port interface. Architecture review
remains responsible for arbitrary application behavior.

All typed handlers receive a context and an explicit cancellation token. Request handlers receive
`IRequestContext<TRequest>`, projector handlers receive `IProjectorContext<TEvent>`, and reactor
handlers receive `IReactorContext<TEvent>`. Each returns `ValueTask<Result>` (requests may also
return `Result<T>`). Application dependencies arrive through constructors.

A projector context carries its typed `Trigger`, the actual `Source` record, and `Batch` metadata
shared by every event in that atomic unit of work. `Identity` and `IsRebuild` forward to `Batch`.
Each event gets its own context, including in batch handlers. The shared non-generic
`IProjectorContext` describes the batch and contains no event or execution authority.
Reactor contexts carry independent system execution authority for each triggering event.

A dependent reaction sequence has one checkpoint. If creation and cancellation of the same
resource must occur in order, put both reactions in one reactor. Different reactors have
independent checkpoints and may run concurrently, so Portia does not offer a cross-reactor
ordering barrier. Determine ordering from the business lifecycle and the recorded outcomes.
A reactor can issue commands or call a gateway directly. When the gateway owns delivery, use the
effect identity and preserve the retry and failure semantics of that delivery.
[Reactor replay contract](design-decisions.md#reactors-model-effects-not-only-commands)

## Projector, port, and store adapter

A read model is a simple data contract. A projection store owns persistence and queries for that
data; a projector applies committed events through it. For example, `AccountReadModel` is the
returned data, `FitzAccountRepository` stores and retrieves it, and `AccountProjector` updates it.
Three roles keep the layers apart:

- **Port (Core).** `IAccountProjectionRepository` declares the writes the projector needs, and
  `IAccountReadRepository` declares what queries read. Both live in
  `Features/Accounts/Repositories` and depend on no provider.
- **Adapter (`{App}.Adapters.{Provider}`).** `Acme.Accounts.Adapters.Fitz` holds
  `Features/Accounts/Repositories/FitzAccountRepository.cs`. It implements the ports and derives
  from or implements the provider store: `FitzKvProjectionStore`, `CassieProjectionStore`,
  `RelationalProjectionStore`, or `IProjectionStore` directly.
- **Projector (Core).** `AccountProjector` takes only the port interface. `PORTIA112` warns when a
  projector, reactor, or request handler takes a concrete store class.

The event producer declares the source it writes with `AddEventStreamSource<TEvent>(pattern)`.
Use a distinct stream area for each new aggregate type and derive the producer declaration and
stream addresses from that area. Areas already shared by applications such as Accounts keep their
existing addresses. A projector can select a wider stream pattern or a narrower resource within
a declared producer area. Startup requires an intersection with a source for at least one event the
projector handles. The error identifies the projector, selector, handled event types, and their
registered source patterns.

Shared application setup supplies the identity and binds the write port to a scoped adapter.

```csharp
var balance = new ProjectorIdentity("AccountProjector", EventStreamPattern.ForTenant("ledger"));
portia.AddEventStreamSource<AccountOpened>(EventStreamPattern.ForTenant("ledger"))
    .AddProjector<AccountProjector, IAccountProjectionRepository>(balance);
services.AddScoped<IAccountProjectionRepository, FitzAccountRepository>();
```

The projector takes an unkeyed constructor parameter of the write port type. Portia resolves
that same scoped instance as `IProjectionStore` to load progress and start the batch.
If only one of several public constructors takes the port, mark it with
`[ActivatorUtilitiesConstructor]`. Host startup rejects missing, duplicate, or non-scoped write
port registrations and separate registrations of the projector. When a scope resolves the writer,
Portia checks the adapter before loading progress. Query handlers use a separate read port and
the same declaration's `Checkpoint`. Use `ForGeneration` to select live or candidate history and
`ForVersion` for stores that support automatic activation.

The adapter can use Fitz KV, Cassie, or a SQL database through ADO.NET. `RelationalProjectionStore`
owns batch lifecycle, checkpoint comparison, and commit evidence. Its adapter supplies the native
commands to read, lock, and advance the checkpoint. Use the batch execution and query methods for the
application's SQL. The [Accounts example](../example/README.md) runs this projector on Fitz KV,
PostgreSQL, and Cassie with the same handlers and event source.

`Cntryl.Portia.Analyzers` supplies the generator for typed dispatch independently of the runtime
package used to compose the application.
Each typed event context carries the projection identity and `context.Batch`. Pass that exact
batch to the scoped application write port. A source from `EventStreamPattern.ForTenant(...)` creates one workload per tenant and binds
its realm to the active tenant ID before checkpoints or reads; `EventStreamPattern.ForPattern(...)`
creates one global workload and requires an exact realm. Hosted workloads require an explicit stable ID in
`AddProjector` or `AddReactor`; that ID is also their checkpoint component name.

A processor name identifies its checkpoint and workload ownership. A duplicate name is rejected
during composition with both component types in the error. On startup, Portia also validates
the configured store's supported identity. Event contract registration identifies serialized
types, while the producer chooses the stream address when writing an event. Use an integration
test against that address to verify that the hosted stream selector includes the intended events.

`IProjectionStore` exposes `LoadCheckpointAsync(identity, ct)` and
`BeginAsync(ProjectionBatchContext, ct)`. The latter returns `IProjectionBatch`, a lifecycle
handle with `CommitAsync(checkpoint, ct)` and `DisposeAsync()`. A store supplies write access
through `IProjectionBatch.Writes`. Generated and manual dispatch carry the same access into
their handlers. The runner closes it before committing and on failure. A saved batch cannot
access another store or a later batch. The application adapter receives every model write.

The adapter may use Cassie, PostgreSQL, Snowflake, or another read-model backend directly. It
retains that backend's native schema, client, and query capabilities; Portia requires no generic
table, graph, time-series, or vector abstraction. A backend that can commit adapter mutations
and the checkpoint atomically implements this projection boundary. A backend or ingestion path
that cannot do so belongs behind an at-least-once reactor with application-owned idempotency.

Commit changes and progress atomically. Successful completion acknowledges the commit under the
store's configured write policy. Buffered stores may lose acknowledged batches on restart, so
recover from the stored checkpoint and retain enough source history to replay. After an error,
an adapter can expose `IProjectionCommitEvidence` on its batch to report that a commit was
acknowledged, rejected, or unconfirmed. Reload authoritative progress before replay. Disposal
releases resources and discards uncommitted changes. `ProjectionBatchContext.Checkpoint`
provides the expected starting progress for conditional writes. Use the complete
`CheckpointIdentity` to separate tenants, components, and rebuild generations. Scoped
adapters may inject `WorkloadContext` to inspect the current workload identity.

## Bulk handling

A projector accepts ordinary per-event handlers, applying them in source order inside
one unit of work. To issue bulk application operations, implement a batch handler:

```csharp
public sealed class AccountProjector(IAccountProjectionRepository accounts)
    : IBatchProjectorHandler<MoneyDeposited>
{
    public async ValueTask<Result> HandleAsync(
        IReadOnlyList<IProjectorContext<MoneyDeposited>> contexts, CancellationToken ct)
    {
        foreach (var context in contexts)
            await accounts.IncrementBalanceAsync(context.Batch, context.Trigger.Metadata.AggregateId, context.Trigger.Amount, ct);
        // An adapter-specific bulk operation can replace this loop.
        return Result.Success;
    }
}
```

Generated batch dispatch delivers contiguous groups for the selected event handler.
It preserves source order across event types and selects more-derived handlers first;
it does not regroup events across intervening event types. All groups within a bounded
batch share one commit. Unhandled events still advance progress.

Set `options.Processing.MaxBatchSize` through a new `ProjectionRunOptions` instance to
bound a batch (default 512). This counts source events, not database write actions.
A short final batch commits at exhaustion. Set the batch size to one for per-event visibility.
Failure rolls back the open batch. Earlier commits remain visible during retry. Each event type
selects one handler mode (`PORTIA028`).
[Performance and scaling](performance-and-scaling.md) measures both paths at 512 events and
explains the semantic tradeoff; select batching for throughput only when one batch is the intended
atomic boundary.

## Results and failure recovery

The planned typed row API gives handlers a writer from their current batch. The handler can
stage data and the runner keeps control of commit and disposal.
[Projection batch writer](projection-batch-design.md)

If a source can reuse offsets after a destructive operation, a projection store can implement
`IProjectionSourceStore`. Portia stages the final source record's identity with the model and
checkpoint in each batch. Before resuming a pass it checks that record once, before opening a
write batch. Missing or changed evidence prevents the pass from advancing. The check covers the
resume record. A query that depends on a particular resource can verify its own source evidence,
as the Accounts balance query does.

Return `Result.Success` only after the handler's work succeeds. Return a failed `Result` with
`RequestError.IsTransient = true` when retrying may succeed. A permanent result faults the hosted
worker immediately. Transient results and unclassified exceptions use the workload's bounded
exponential backoff, capped by `MaximumFailureDelay`, and fault at `FailureAttemptLimit`.
Database exceptions use the provider's `IsTransient` classification. Invalid arguments, disposed
objects, and unsupported operations stop immediately. Other unexpected exceptions receive bounded
retries rather than an unlimited retry loop.
Every retry creates a fresh DI scope and reloads authoritative progress. A successful pass resets
the consecutive-failure count. Cancellation requested by the worker stops processing normally;
an unrelated cancellation exception is a failed operation and receives bounded retries.

Dispatch stops at the first failed result. A projector disposes its uncommitted transaction;
a reactor leaves its checkpoint unchanged, although effects already performed may be repeated.
A successful batch is the unit of progress, so earlier committed batches remain committed.
`default(Result)` is invalid and faults rather than silently advancing progress.

Unhandled events advance source progress.

Scenario runs surface `ProcessorFailureException`. Its `Identity`, `Stage`, `Checkpoint`,
`FirstSource`, and `LastSource` identify the failing operation and source range. `Checkpoint` is
null when loading progress failed. `Error` retains a
returned failure; `InnerException` retains a thrown exception. A secondary transaction or source-enumerator cleanup
failure is retained in `CleanupException` rather than replacing the original failure. Source and
tenant values stay in diagnostic properties rather than framework-generated exception messages.

A commit exception can have an uncertain outcome. The diagnostic checkpoint is the last progress
confirmed by this attempt; reloading the store determines what actually committed. Never retry
using the diagnostic alone. Hosted workers perform that reload automatically.

Hosted failures produce structured logs with the component, stage, attempt, retry or stop decision,
and planned delay, alongside the existing worker-failure telemetry. A terminal
`WorkloadFailureException` retains the pass diagnostic and faults the worker; no event is skipped.

## Operator inspection of a projector or reactor

Each hosted projector and reactor exposes one status RPC while its worker owns the workload.
Shared application setup supplies the client; `AddWorkers()` activates the component endpoints.
This is an operator capability: ordinary application-user access does not grant inspection access.
An API, another worker, or an administrative tool can call it with operator credentials using the
component's registered name:

```csharp
var status = provider.GetRequiredService<IProcessorStatusClient>();
var result = await status.GetAsync("AccountProjector", tenant, actorToken, ct);
```

For status during worker outages, enable `fitz.AddProcessorStatusReader()` on a separately hosted
operator service. Register the same workloads, checkpoint repositories, and Fitz application or
fleet on that service. The reader runs without `AddWorkers()`. The client first tries the owning
worker for live evidence. The owner response budget covers the four two-second probes and allows
another second to return partial evidence. If the owner route is unavailable, backpressured, or
exceeds that budget, the client tries the independent reader within the caller's deadline.
Authentication and authorization failures remain ordinary request results.

Pass `null` for the tenant of a global component. Client and worker use the same Fitz application
or fleet configuration. Requests pass through the ordinary RPC identity and authorization pipeline.
Set `PORTIA_SYSTEM_ADMIN_ROLE` to the application role required for inspection. Portia reads the
configuration key or environment variable and requires that role on an authenticated identity,
honoring the identity's role claim type. A role on an unauthenticated identity grants no access.
Missing or blank role configuration denies access. No custom authorizer is required. If the
application already registers an `IOperationalAuthorizer`, that policy must also permit
`OperationalAccess.Read` in the requested scope.
These checks apply to both RPC and local request-bus calls. Durable operations do not have to be
enabled to inspect progress.

`Progress` reports the authoritative committed checkpoint, observed source position, pending
records, caught-up status, and observation time. Projectors load progress from their native
repository and reactors load their checkpoint store. If checkpoint loading fails, `Progress` is
null and `CheckpointError` explains why. `SourceError` reports a failed source probe while retaining
the committed checkpoint. `FailureError` reports an unavailable journal. Caller cancellation still
propagates.

`Execution` reports the current observed phase, reason, and next action. During retry backoff it
includes the eligible time and failure count. Processing observed for at least 30 seconds is
reported as `long_running`. With operations enabled, `Attempt` and `Repair` explain durable
evidence, including uncertain commit outcomes and an approved resume when required. A journaled
transient failure remains `retry_wait` with its next eligible time when status is read independently
of the worker. A permanently failed or exhausted processor remains `blocked` until an approved
repair is queued. A journaled attempt is historical evidence.

`Owner` reports local execution or an independent Fitz lease observation. A confirmed false value
produces `owner_unavailable`; a failed probe leaves `HasOwner` null and retains `Owner.Error` while
`Execution` reports `observation_unavailable` for the `owner` stage. `CheckpointError`,
`SourceError`, and `FailureError` similarly distinguish unavailable authoritative or advisory
observations without discarding any checkpoint or repair evidence that was read successfully.
Confirmed status never advances checkpoints, invokes handlers, or changes repair approval.

Counts describe unread source records, including events without a matching handler. Cursors remain
opaque. An event-store provider can implement `IDomainEventProgressReader` to measure progress;
unavailable measurements are null. Fitz uses resource metadata and a bounded probe of at most
1,024 records, plus one preceding record when validating a caught-up checkpoint. Each diagnostic
read requests a 256 KiB provider byte budget. When that cannot establish an exact backlog,
`PendingEventsLowerBound` reports the observed minimum and `PendingEvents` remains null. Expired
or withheld history is not counted as readable work or treated as evidence of complete history.
The in-memory store supplies exact measurements.
An unchanged checkpoint with no pending work means caught up; repeated unchanged checkpoints with
pending work show that processing is not advancing. A status response is an observation, not a
guarantee that no new events have arrived since it was sampled.

Pattern reads return `IAsyncEnumerable<DomainEventRecord>`. `ResourceOffset` is the physical offset
inside the concrete resource stream; `NextCursor` is the opaque position immediately after that
record in the selected pattern. Keep the cursor unchanged and use it with the same reader and pattern.
Readers bind each cursor to the pattern that issued it. Every reader raises
`InvalidEventCursorException`, a subtype of `ArgumentException`, for a cursor that is malformed,
issued by another kind of reader or for another pattern, or positioned before retained history or
beyond the current tail. The in-memory store also binds its cursors to the store instance. Fitz
cursors stay valid across `FitzEventStore` instances over the same broker. A cursor from another Fitz
deployment with the same pattern is detected only when its position is outside that source's
history. Token checks are raised when the read is requested; Fitz raises a realm or area retention
check during enumeration. Catch the typed exception to resynchronize, for example from
`GetTailCursorAsync`. Storage, data-integrity, and cancellation failures can occur while
enumerating, including after records have already been yielded.

A committed checkpoint is a cursor, so it is rejected the same way. A processor whose checkpoint was
written before this binding, or for another source, stops at the `Reading` stage without handling
events; reset or rebuild it to continue.

Use `IDomainEventReader.GetTailCursorAsync` to obtain a next-read cursor for a resync hint. It is a
snapshot, so later appends may be beyond it. The default implementation reads the selected pattern
from its start. Fitz uses resource metadata for a resource tail and scans realm or area history from
the beginning in bounded-size pages. The number of pages is not bounded, so work grows with retained
history and concurrent appends can extend the scan.
`EventStreamProgress.SourcePosition` remains a nullable progress measurement and can be unknown even
when a caller needs a tail cursor.

Status subscription and cleanup retries run independently of event processing. A temporary RPC
failure does not stop healthy projectors or reactors. Revoked callbacks refuse inspection even
when broker withdrawal needs a retry.

## Observe freshness for an advisory read

When a business preflight requires a caught-up projection, call
`ProjectionFreshnessObserver.ReadCaughtUpAsync(identity, tenant, read, ct)` from its read repository.
The observer binds the identity to the tenant, calls the repository once for a snapshot, and
checks the snapshot's identity and source evidence. It returns the model when the sample confirms
the captured checkpoint was caught up. Behind or unknown freshness yields a transient
`Unavailable`. A failed repository result passes through, and a caught-up model can still represent
an absent row.

```csharp
var balance = await observer.ReadCaughtUpAsync(identity, tenant,
    (bound, token) => projection.ReadAsync(bound, accountId, token), ct);
```

Freshness is advisory and applies at the sample time. An operation that needs another owner's
business decision still requires its committed outcome. [Validation authority](validation-authority.md)

Use `ObserveAsync` when a caller wants the snapshot even if freshness is behind or unknown.
Accounts exposes `ReadWithFreshnessAsync(tenant, accountId, ct)` for those callers and returns
the captured balance and freshness as a `Result<ProjectionObservation<AccountReadModel?>>`.

1. Declare one `ProjectorIdentity` in application setup. Use it for worker registration and pass
   its `Checkpoint` to readers. Call `BindTenant(tenant)` before reading. It binds a
   tenant template or checks that the tenant matches a fixed realm. In one storage snapshot, read
   the model, the checkpoint, and the last applied `DomainEventPosition` committed with it.
2. Pass the repository's `Result<ProjectionSnapshot<TModel>>` to
   `ProjectionFreshnessObserver.ObserveAsync(read, ct)`. A repository error goes directly to the
   caller. Use `Result.Map` on the observation when the caller needs a different model shape.
   `AddPortia()` registers the observer. It uses a registered `IDomainEventProgressReader` or the event reader's
   progress capability for one sample at the supplied checkpoint. It verifies the last applied
   event's identity at its physical stream offset so reused offsets alone cannot establish freshness.
3. Let the application choose how to use the observation. `CaughtUp` means the selected projection
   had no remaining work at the time of the sample. `Behind` may include an exact pending record
   count or a proven lower bound. The result includes the source sample time when available.
   Missing, mismatched, or unavailable evidence yields `Unknown`.
   A successful snapshot read still returns its model when freshness is `Behind` or `Unknown`.
   Cancellation propagates to the caller.

```csharp
public async ValueTask<Result<ProjectionObservation<AccountReadModel?>>> ReadWithFreshnessAsync(
    TenantId tenant, Uuid accountId, CancellationToken ct)
{
    var read = await projection.ReadAsync(identity.BindTenant(tenant), accountId, ct);
    var observation = await observer.ObserveAsync(read, ct);
    return observation.Map(value => new ProjectionObservation<AccountReadModel?>(value.Model?.Balance, value.Freshness));
}
```

The observer measures the captured checkpoint even if the projector commits a newer batch during
the source sample. Pending records count across the selected pattern, including audits and work
for other rows. The [Accounts repository](../example/src/Acme.Accounts.Host/Persistence/AccountProjectionReader.cs)
exposes this alongside its per-account balance verification. The withdrawal handler calls
`ReadCaughtUpAsync` for a new request. The race test lets two withdrawals pass against the same
observed balance and verifies that both commits contribute to the resulting negative balance.
[Withdrawal handler](../example/src/Acme.Accounts.Core/Features/Transactions/Handlers/WithdrawFundsHandler.cs) ·
[Withdrawal race](../example/test/Acme.Accounts.Core.Tests/TransactionFeatureTests.cs) · [Validation authority](validation-authority.md)

## Business outcome validation

A successful cross-aggregate read is advisory. When an operation relies on that assumption,
reactors and commands must obtain authoritative participant outcomes through choreography and
resolve failures by rejection, compensation, or intervention. For example, a positive stock lookup
still requires `InventoryReserved` or `InventoryReservationRejected` before the Order resolves.

A business rejection can be successfully processed: after durably recording the required Order
rejection or compensation request, return `Result.Success`. A failed processing `Result` means
required work remains incomplete and must prevent checkpoint advancement. Framework retries and
worker faults do not replace business outcome validation. See
[validation authority](validation-authority.md).

## Reactions

A reactor performs an application effect after observing an event. Start with a class that
implements `IReactorHandler<TEvent>` and inject only the application services it uses.

Dispatch a command when the behavior is a reusable application operation, needs the request
authorization and handler pipeline, or can also originate outside the reactor:

```csharp
public sealed class AccountReactor(IRequestBus bus) : IReactorHandler<MoneyDeposited>
{
    public ValueTask<Result> HandleAsync(IReactorContext<MoneyDeposited> context, CancellationToken ct) =>
        bus.SendAsync(
            new SendDepositReceipt(context.Trigger.Metadata.AggregateId, context.CreateEffectId("deposit-receipt")),
            context, ct);
}
```

Register it alongside the application's other workloads:

```csharp
services.AddPortia()
    .AddReactor<AccountReactor>("AccountReactor", EventStreamPattern.ForTenant("ledger"))
    .AddFitz(configuration.GetSection("Fitz"), fitz => fitz.UseKvCheckpoints("kv://accounts/progress/checkpoints"))
    .AddWorkers();
```

The stable name identifies worker ownership and its checkpoint. When moving a single-event reactor
to this registration, keep the name, source pattern, and effect identities used by recipients.
A tenant template selects one workload per active tenant, and a fixed realm pattern selects a
global workload. The checkpoint store is host configuration. Implement a handler interface for
each event the reactor needs under that checkpoint. The runner skips unrelated events and
preserves each handled event's execution and causation.

`SendAsync` creates a child request from that event's reaction context, preserving its
system actor, correlation, and causation. Forward the command's `Result` when it completes the
reaction's required work. Use `SendAsync<T>` to consume a participant's returned decision and
record the required follow-up before returning processing success.

Use the receiver's stable effect ID to interpret a replay. If a receiver committed a refusal
before the reply went missing, the first reactor attempt leaves progress fixed. On replay,
the receiver returns the recorded refusal for that ID even if stock is now available. The reactor records the parent
rejection before advancing. A receiver's transport or authorization error leaves the parent
pending. This sequence uses the existing typed result and a retry of the original effect.
[Executable lost-reply case](../test/Portia.Tests/Operations/OperationalValidationAuthorityTests.cs)

Carry a stable business identity into the command or integration call.
`context.CreateEffectId(effectName)` derives a stable UUID from the reactor/checkpoint identity,
source event ID, and effect name. Give each effect caused by the same event a distinct name.
Each effect commits independently of the checkpoint.
Its workload name, tenant, reactor name, source event ID, and effect name are explicitly
length-prefixed before UUID derivation. The format is independent of record `ToString()` output;
valid names containing colons, UUIDs, or record-formatting text cannot consume adjacent fields.
Effect names must contain well-formed UTF-16. The helper derives only a key; the application owns
any deduplication, tracking, and resolution of pending or unknown external effects.

Portia checkpoints each bounded reactor batch after all its handlers succeed. Single-event
handlers receive one event at a time, in source order. A failure or interruption can replay
effects from the last uncheckpointed batch with their original effect IDs. Implement a batch
handler when the application can use bulk I/O for contiguous events of the same type:

```csharp
public interface IAccountReactions
{
    ValueTask SendReceiptAsync(MoneyDeposited ev, IExecutionContext context, CancellationToken ct);
}

public sealed class AccountReactor(IAccountReactions accounts) : IBatchReactorHandler<MoneyDeposited>
{
    public async ValueTask<Result> HandleAsync(
        IReadOnlyList<IReactorContext<MoneyDeposited>> contexts, CancellationToken ct)
    {
        foreach (var context in contexts)
            await accounts.SendReceiptAsync(context.Trigger, context, ct);
        return Result.Success;
    }
}
```

Register `IAccountReactions` through ordinary scoped DI and the reactor through
`AddReactor<AccountReactor>("AccountReactor", EventStreamPattern.ForTenant("ledger"))`. The
checkpoint store is host configuration, such as Fitz `UseKvCheckpoints`; the reactor does not take
`IProjectionCheckpointStore`.

Every event retains its own system execution identity and causation. Do not use the
first event's context for the whole batch. Checkpoints advance only after processing
succeeds, but external effects can already have occurred when a later effect or checkpoint
write fails. Both command handlers reached from reactors and direct effects must tolerate replay;
batching is not an external transaction or an exactly-once guarantee. Use the triggering
`DomainEventMetadata.EventId` as the deduplication key when the target supports one.

## Cassie persistence

Derive the adapter from `CassieProjectionStore` for native Cassie SQL updates and queries with an
atomic Portia checkpoint. `AddCassie(...)` supplies shared infrastructure, and scoped DI binds the
adapter to the write port declared by `AddProjector<TProjector, TWritePort>`. The
[Cassie guide](cassie-projections.md) shows the data contract, adapter, projector, and registration.

## Fitz KV persistence

An application already running on `Cntryl.Portia.Fitz` has a durable store it is connected to, and
`Cntryl.Portia.Fitz` bundles both halves of the storage contract against it. Neither one is a turnkey
projection: a projection is the application's own data model, so the framework supplies the
transaction and the checkpoint and the application supplies the reads and writes that share them.

Three pieces make one Fitz projection, each in its own layer:

- **Port (Core).** `Features/Accounts/Repositories/IAccountProjectionRepository.cs` declares what the
  projector reads and writes. Queries use a separate read port, `IAccountReadRepository`.
- **Adapter (`Acme.Accounts.Adapters.Fitz`).** `Features/Accounts/Repositories/FitzAccountRepository.cs`
  implements both ports and derives from `FitzKvProjectionStore`. Call `GetBatchTransaction(batch)`
  to borrow native KV access for the batch supplied to the write port. Portia owns commit, rollback, and disposal.
- **Registration.** Core's feature file registers the projector and reactor. Host composition
  registers the adapter as the store behind the port.

```csharp
// Core: Features/Accounts/Repositories/IAccountProjectionRepository.cs
public interface IAccountProjectionRepository
{
    ValueTask IncrementBalanceAsync(ProjectionWriteBatch batch, Uuid accountId, int amount, CancellationToken ct);
}

// Core: Features/Accounts/Repositories/IAccountReadRepository.cs
public interface IAccountReadRepository
{
    ValueTask<Result<ProjectionSnapshot<AccountReadModel?>>> ReadAsync(
        CheckpointIdentity identity, Uuid accountId, CancellationToken ct);
}
```

```csharp
// Acme.Accounts.Adapters.Fitz: Features/Accounts/Repositories/FitzAccountRepository.cs
public sealed class FitzAccountRepository : FitzKvProjectionStore,
    IAccountProjectionRepository, IAccountReadRepository
{
    readonly FitzKvProjectionTable<Uuid, AccountReadModel> _balances;

    public FitzAccountRepository(IKvClient kv, string route)
        : base(kv, route, AccountsPortiaExtensions.BalanceProjection)
    {
        _balances = new(this, static id => FitzKvProjectionKey.Text("balance", id.ToString()),
            "balance-v1", AccountsJsonContext.Default.AccountReadModel,
            static (id, row) => id == row.AccountId);
    }

    public async ValueTask IncrementBalanceAsync(ProjectionWriteBatch batch, Uuid accountId, int amount, CancellationToken ct)
    {
        var writer = batch.Writer(_balances);
        var current = await writer.GetAsync(accountId, ct);
        var balance = checked((current?.BalanceCents ?? 0) + amount);
        await writer.PutAsync(accountId, new AccountReadModel(accountId, balance), ct);
    }

    public ValueTask<Result<ProjectionSnapshot<AccountReadModel?>>> ReadAsync(
        CheckpointIdentity identity, Uuid accountId, CancellationToken ct) =>
        _balances.ReadSnapshotAsync(identity, accountId, ct);
}
```

Choose a stable key codec, a format tag, and source-generated JSON metadata when declaring a
`FitzKvProjectionTable<TKey, TValue>`. An optional validator checks the relationship between the
stored key and value. The write batch binds the table to its owning repository. Its writer supports
`GetAsync`, `GetManyAsync`, `PutAsync`, and `PutManyAsync`, including reads of staged changes.
The table checks the configured batch limit before performing a multi-row operation and validates
all rows before staging a multi-row write.

Use the same projector declaration for the Fitz store and hosted registration. The store validates
the source area and resource when a tenant template binds to a realm. Live and candidate generations
of this source keep their existing storage identities.

`ReadSnapshotAsync` opens a committed read transaction for the exact checkpoint identity and captures
the row and progress together. Supply a same-transaction source read when the projection retains
source evidence in the same native transaction. The Fitz store writes that evidence with each
runner checkpoint and verifies it before replay resumes. Existing checkpoints without committed
Fitz source evidence require a rebuild in a fresh generation. An unsupported value tag, malformed
payload, or stored value that fails validation
returns `Unavailable` with rebuild guidance. Use a fresh generation for a format change.

Core's feature file registers the typed workloads, which name no provider. The projector is the
`AccountProjector` from [Bulk handling](#bulk-handling), and `WelcomeMailer` is a typed reactor:

```csharp
// Core: Features/Accounts/AccountsPortiaExtensions.cs
var ledger = EventStreamPattern.ForTenant("ledger");
var balance = AccountsPortiaExtensions.BalanceProjection;
builder.AddProjector<AccountProjector, IAccountProjectionRepository>(balance)
    .AddReactor<WelcomeMailer>("WelcomeMailer", ledger);
```

Host composition supplies the Fitz client, the checkpoint route for reactors, and the store:

```csharp
// Host composition
services.AddScoped(sp => new FitzAccountRepository(
    sp.GetRequiredService<IFitzClientAccessor>().Client.Kv, "kv://accounts/balances/projection"));
services.AddScoped<IAccountProjectionRepository>(sp => sp.GetRequiredService<FitzAccountRepository>());
services.AddScoped<IAccountReadRepository>(sp => sp.GetRequiredService<FitzAccountRepository>());

services.AddPortia()
    .AddAccountsFeature(tenant, configuration)
    .AddFitz(configuration.GetSection("Fitz"), fitz => fitz.UseKvCheckpoints("kv://accounts/progress/checkpoints"))
    .AddWorkers();
```

`AddFitz` registers `IFitzClientAccessor` and the adapter takes `Client.Kv` from it. Pass the
shared `balance` identity to the read adapter and bind its tenant before querying. The reader
can use a different adapter as long as it serves the selected projection.

Each Fitz candidate owns a resource derived from its bound checkpoint identity. Open a read transaction
with `BeginReadAsync(identity, ct)` and inspect its `Route` to identify the exact resource. Verify the
checkpoint and representative queries before application-managed cutover. Once a candidate is retired,
stop its workers and readers before deleting that resource. Rebuild candidates created under the old
shared-resource layout. Ordinary tenant queries continue to open the live resource.

The projector depends on the port and the registered store supplies that same adapter instance for
its data and checkpoint transaction. One adapter instance owns one open
transaction, so a second `BeginAsync` is rejected while the first acquisition or batch is active.
Dispose the first batch before opening another; this prevents silently retargeting its writes.

The route an adapter is constructed with is a base, not the resource every batch writes. Fitz KV
locks a whole resource for a read-write transaction's lifetime, not just the keys it touches, so
Portia derives one resource per workload (one projector in one realm, and so one per tenant of a
tenant-template projector), and no two workloads can contend for a lock however the routes are
configured.

An adapter serves exactly one projector, named when it is constructed. Native query methods can open
`BeginTenantReadAsync(tenant)` for a tenant-template projector, or `BeginReadAsync(realm)` with the realm
of a global projector's pattern. These reads are always read-only, so a query never holds the lock the
projector writes under.
They are refused while a batch is open on the same adapter instance: that read would see only
committed data. A write method uses the table writer or `GetBatchTransaction(batch)` to see staged changes.
Pass the same `ProjectorIdentity` to the adapter and to `AddProjector`. Its name is also the checkpoint
name. A hosted projector whose adapter was built for any other name stops the host
when it starts, and an adapter driven outside hosting throws on its first checkpoint load, rather
than committing data to a resource its reads never open.

A read opens one realm, so a tenant-template projector's data is only ever read one tenant at a time.
A view across tenants is a different query with its own projector: register a global projector that
builds that read model, rather than opening every tenant's resource in turn.

`UseKvCheckpoints` is host configuration for reactors. Their effects can never join a transaction, so
their progress is an independent KV write. Its route is a base as well: one checkpoint store serves
every reactor, and each reactor in each tenant gets its own derived resource, so one tenant's save
never waits on another's. It is an explicit selection rather than a default: a reactor that silently
fell back to an in-memory checkpoint would reissue its entire backlog of external effects after
every restart. A reactor class never takes `IProjectionCheckpointStore`.

A custom reactor checkpoint store configured at the host must implement the public
`IConditionalProjectionCheckpointStore` contract. Each pass supplies both the checkpoint it loaded
and the checkpoint it reached; the store must compare opaque cursor equality and atomically reject
stale writers with `ProjectionConcurrencyException`. Reactor hosting rejects an
unconditional-only store rather than silently allowing an older owner to overwrite newer progress.

Fitz KV commits default to `KvDurability.Buffered`; stream appends remain synchronous. Projection
data and checkpoint advance atomically, but a crash can rewind recent KV progress and trigger
replay. Reactor effects must tolerate replay regardless of persistence mode. Select synchronous
KV commits explicitly with `UseKvCheckpoints(route, KvDurability.Sync)`, the four-argument
`FitzKvProjectionStore` base constructor, or the three-argument tenant snapshot store constructor.

Checkpoint values use a fixed format prefix followed by the backend-owned cursor as UTF-8.
Readers accept this format only. Unversioned values, including historical eight-byte offsets,
are rejected without rewriting stored progress.

Fitz KV locks a route at BEGIN rather than detecting the conflict at COMMIT, so a losing writer is
rejected before staging anything. Both stores translate that into the adapter-neutral
`ProjectionConcurrencyException` a hosted component already knows to treat as retryable, whether it
surfaces at begin or at commit.

### Paged directories

A read model that callers list, sort, and page (teams, members, documents) fits
`Cntryl.Fitz.Extensions`' `KvDirectory<T, TKey>`: its declared covering indexes make each page one
bounded range scan with a keyset cursor. Every directory operation takes an open `IKvTransaction`,
so it composes with both halves of the adapter: the projector writes through `Transaction`, and
queries read through `BeginTenantReadAsync`. The directory can use the same name in each isolated resource.

The ports and events live in Core and the adapter in `Acme.Teams.Adapters.Fitz`:

```csharp
[Discriminator("teams.team_created", 1)]
public sealed record TeamCreated(string Name) : DomainEvent;

[Discriminator("teams.team_renamed", 1)]
public sealed record TeamRenamed(string Name) : DomainEvent;

public sealed record Team(Uuid Id, string Name);

// The projector's port
public interface ITeamProjectionRepository
{
    ValueTask AddAsync(Team team, CancellationToken ct);
    ValueTask RenameAsync(Uuid id, string name, CancellationToken ct);
}

// The query port
public interface ITeamReadRepository
{
    ValueTask<Team?> GetAsync(TenantId tenant, Uuid id, CancellationToken ct);
    ValueTask<Page<Team>> ListAsync(TenantId tenant, int take, string? cursor, CancellationToken ct);
}

public sealed class TeamProjector(ITeamProjectionRepository teams)
    : IProjectorHandler<TeamCreated>, IProjectorHandler<TeamRenamed>
{
    public async ValueTask<Result> HandleAsync(IProjectorContext<TeamCreated> context, CancellationToken ct)
    {
        await teams.AddAsync(new Team(context.Trigger.Metadata.AggregateId, context.Trigger.Name), ct);
        return Result.Success;
    }

    public async ValueTask<Result> HandleAsync(IProjectorContext<TeamRenamed> context, CancellationToken ct)
    {
        await teams.RenameAsync(context.Trigger.Metadata.AggregateId, context.Trigger.Name, ct);
        return Result.Success;
    }
}
```

```csharp
// Acme.Teams.Adapters.Fitz: Features/Teams/Repositories/FitzTeamRepository.cs
public sealed class FitzTeamRepository(IKvClient kv, ProjectorIdentity projector)
    : FitzKvProjectionStore(kv, "kv://directory/teams/projection", projector),
      ITeamProjectionRepository, ITeamReadRepository
{
    static readonly KvDirectoryIndex<Team> ByName = new(
        "by_name", 1, static team => [team.Name.ToUpperInvariant()]);

    static readonly KvDirectory<Team, Uuid> Teams = new(
        "teams", PortiaJsonMetadata.For<Team>(), static team => team.Id, static id => [id.ToGuid()], [ByName]);

    // Projector side: every write joins the batch's transaction, so it commits with the checkpoint.
    public ValueTask AddAsync(Team team, CancellationToken ct) => Teams.InsertAsync(Transaction, team, ct);

    public async ValueTask RenameAsync(Uuid id, string name, CancellationToken ct)
    {
        // The previous value names the index rows to replace. It is read through Transaction, not
        // BeginReadAsync, which is refused mid-batch because it cannot see the batch's own writes.
        var current = await Teams.GetAsync(Transaction, id, ct)
            ?? throw new InvalidOperationException($"Team '{id}' was renamed before it was created.");
        await Teams.ReplaceAsync(Transaction, current, current with { Name = name }, ct);
    }

    // Query side: one read-only transaction per call, on the resource the projector writes for this tenant.
    public async ValueTask<Team?> GetAsync(TenantId tenant, Uuid id, CancellationToken ct)
    {
        await using var tx = await BeginTenantReadAsync(tenant, ct);
        return await Teams.GetAsync(tx, id, ct);
    }

    public async ValueTask<Page<Team>> ListAsync(TenantId tenant, int take, string? cursor, CancellationToken ct)
    {
        await using var tx = await BeginTenantReadAsync(tenant, ct);
        return await Teams.QueryAsync(tx, ByName.Query().Take(take).After(cursor), ct);
    }
}
```

```csharp
// Core: Features/Teams/TeamsPortiaExtensions.cs
var directory = new ProjectorIdentity("TeamProjector", EventStreamPattern.ForTenant("teams"));
builder.AddProjector<TeamProjector, ITeamProjectionRepository>(directory);

// Host composition
services.AddScoped(sp => new FitzTeamRepository(sp.GetRequiredService<IFitzClientAccessor>().Client.Kv, directory));
services.AddScoped<ITeamProjectionRepository>(sp => sp.GetRequiredService<FitzTeamRepository>());
services.AddScoped<ITeamReadRepository>(sp => sp.GetRequiredService<FitzTeamRepository>());
services.AddPortia().AddFitz(configuration.GetSection("Fitz"));
```

`FitzKvDirectoryProjectionTests` runs this example against a real broker (only the base route is
injected, so each run writes its own resources) from appended events through the projector pass
to paged reads.

The projector depends on `ITeamProjectionRepository` and the registered store supplies the adapter
behind it, so its writes and its checkpoint share one instance; query callers depend only on
`ITeamReadRepository` and never see the checkpoint API. A page's `NextCursor` goes back to the caller as
an opaque string. It is bound to the tenant's resource, so a cursor from one tenant's list is
rejected with `KvDirectoryQueryError.CursorMismatch` on another's rather than paging from a foreign
key. The caller-owned `QueryAsync` overload needs `Cntryl.Fitz.Extensions` 1.4.0 or later with
`Cntryl.Fitz.Core` 1.4.0 or later. `Cntryl.Portia.Fitz` supplies the core package but not the
extensions, so reference `Cntryl.Fitz.Extensions` 1.4.0 or later directly.

### Publish a side-by-side generation

Configure the projector and its Fitz KV store with the same `ProjectorIdentity` and
`ForVersion(modelVersion, generation: generation)`. Omit the generation to start with the
model version. To rebuild an unchanged model or roll back to an earlier model shape, declare
the shape under a higher generation.

Fitz opens a separate KV resource for each build. Projection batches commit rows, checkpoints,
and source evidence synchronously. Portia captures a replay target, checks the retained source,
and publishes the exact ready build against its predecessor. When retiring the predecessor's
writer, Portia verifies its latest checkpoint against the candidate's event source under the
same native transaction that seals the fence. The predecessor stays available to reads during replay.
A publication interrupted after fencing the predecessor leaves it readable until the replacement
finishes publication.

Use `ReadServingAsync` in a derived repository's ordinary read methods. The callback receives the
native read transaction and the identity of the compatible serving generation. Materialize the
result inside that callback. The original generation stays available to readers that already pinned
it. A host with an incompatible shape receives retryable unavailability. Inspect a candidate by
requesting its exact checkpoint identity explicitly. Keep retired resources while readers may
still have them pinned.


## Storage implementations

Start with one read model, one port, one store adapter, and one projector. Pick the backend by the
queries the feature needs and by what its write path can commit atomically:

| Need | Starting point |
| --- | --- |
| Native SQL in Cassie | [Derive an adapter from `CassieProjectionStore`](cassie-projections.md#composition). Portia and Cassie own the transaction and checkpoint plumbing. Supply the schema, scoped keys, SQL, and projector handlers. |
| Keyed state in Fitz | [Derive an adapter from `FitzKvProjectionStore`](#fitz-kv-persistence). Put model keys and the checkpoint in the same KV transaction. |
| Another transactional backend | Implement `IProjectionStore` on the adapter and return an `IProjectionBatch` from its transaction. Run `ProjectionStoreConformance` against the actual backend. The conformance suites below describe the probe it implements. |
| A target with a separate commit boundary | Use a reactor and supply a stable effect ID that the target can use for deduplication or reconciliation. |

For a rebuild, write to a candidate generation, check its checkpoint and representative queries, then
select the generation through the application's query configuration. Scope model keys and query
predicates by generation and, for per-tenant projections, by tenant. Use committed command outcomes
when clients need immediate confirmation while the projection catches up.

The contract supports either a live transaction or buffered writes:

- **EF Core relational providers:** the repository's scoped `DbContext` uses one
  transaction for projection writes and checkpoint advancement. Multiple contexts must
  share the same connection and transaction. Dispose/reset failed work before reuse.
  See [EF Core transactions](https://learn.microsoft.com/en-us/ef/core/saving/transactions).
- **ADO.NET:** application commands and the checkpoint command use the same connection
  and `DbTransaction`. See [ADO.NET local transactions](https://learn.microsoft.com/en-us/dotnet/framework/data/adonet/local-transactions).
- **DynamoDB:** begin buffering, combine application writes and checkpoint advancement
  in `TransactWriteItems`, and discard the buffer on disposal. Coalesce changes to the
  same item; a transaction cannot contain multiple actions on one item. The transaction
  allows at most 100 actions and 4 MB, within one account and Region. Reserve capacity
  for checkpoint writes and enforce optimistic conditions for read-modify-write operations.
  See [TransactWriteItems](https://docs.aws.amazon.com/amazondynamodb/latest/APIReference/API_TransactWriteItems.html).

These recipes apply when the application supplies its own adapter. The framework cannot predict
how many backend writes an event causes. Applications must select suitable
batch sizes and their adapters must enforce backend limits without partially committing
an oversized projection batch. Test atomicity, conditional conflicts, cancellation,
and ambiguous commit responses against the chosen backend.

`Cntryl.Portia.Testing` turns the storage requirements into executable suites (all in the
`Cntryl.Portia.Testing` namespace). Implement their small probe interfaces in the application's
storage test project and run `VerifyAsync` from the test framework already in use:

- `ProjectionStoreConformance` verifies atomic data/checkpoint commits, rollback, optimistic
  conflicts reported as the adapter-neutral `ProjectionConcurrencyException`, authoritative
  reloads, rebuild isolation, and that checkpoints for another realm or area are independent.
- `EventStoreConformance` verifies append ordering, offset resumption, that an append expecting
  a position behind or ahead of the stream fails with `EventStreamConcurrencyException` and
  writes nothing, and that a pattern read excludes other realms and areas.
- `ReactionDeduplicationConformance` verifies an optional application deduplication primitive.
  It cannot prove crash atomicity between an external effect and its bookkeeping; use an
  idempotent sink or an integration-specific transactional inbox/outbox when that guarantee is
  required.

The suites throw `ConformanceViolationException` on a violation. The bundled Fitz adapters run
them too: `FitzEventStore` and `FitzKvProjectionStore` are verified against a real broker in the
repository's own integration suite, and any future official adapter must pass the applicable
suites before it ships.

The broader first-party Cassie and userland storage boundary is recorded in
[platform vision](platform-vision.md).
