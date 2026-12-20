# Fitz integration

`Cntryl.Portia.Fitz` supplies event storage, KV-backed projection and checkpoint stores, and
request transports. Use the client versions declared in [Directory.Packages.props](../Directory.Packages.props)
with a compatible Wire 3 broker. Local integration, example, benchmark, and crash-durability
fixtures use `ghcr.io/cntryl/fitz:latest` by default. Set `FITZ_TEST_IMAGE` to use a different image.

See [application setup](application-setup.md) for registration and worker hosting.
Broker storage and protocol upgrades follow the [broker migration guide](https://github.com/cntryl/fitz/blob/main/docs/operations/migration-guide.md).

## Provider replacement points

`AddFitz` registers portable defaults with `TryAdd`. Register a replacement before
calling either method. Replacing one capability leaves the other defaults available. Choose
route-specific projection, checkpoint, tenant snapshot, and operations stores explicitly. Select
managed request workers by transport when a host supplies a different inbound consumer.

| Capability | Application contract and delivery |
| --- | --- |
| Workload coordination | `IWorkloadPartitionCoordinator` places shards through renewable Fitz leases tied to live sessions. Checkpoint and journal writes enforce their own fences. |
| Streams | `IEventStore` provides ordered committed events, expected positions, and unknown commit outcomes. |
| KV | Use the existing projection, checkpoint, tenant snapshot, and operations contracts. An application's repository owns native query semantics. Transactional projectors commit model writes and their checkpoint together. |
| Queues | `IRequestQueuePublisher` and `IRequestQueueConsumer` expose typed work. Fitz acceptance is best effort across crashes. Use durable intent and stable operation IDs for required work. |
| Notices | The managed Fitz client exposes native live signals. Processor wakeups still use the Fitz event-store adapter and recover from committed progress. |
| RPC | `IRemoteRequestSender` distinguishes completed requests, confirmed non-dispatch, forwarded cancellation, and unknown outcomes. |
| Schedules | `IRequestScheduler` ensures, schedules, and cancels definitions. Fitz persists definitions and delivers their firings live. |

Fitz-specific adapters take `IFitzClientAccessor` explicitly. Use `Client.Kv`, `Client.Stream`, or
`Client.Schedule` when your adapter needs native domain features, such as broker-specific cursor
positions. Portia supplies no separate raw domain client registrations.

`AddBootstrap` joins the fleet's workload assignment. Fitz places global handlers by name and
per-tenant handlers with the rest of that tenant's workloads. A new owner can run the handler again.

Keep the broker's `FITZ_KV_IDLE_TRANSACTION_TTL_SECS` below the configured
`FleetRunOptions.PartitionStopTimeout` so an abandoned KV transaction cannot hold a workload lock
past handoff. Fitz defaults this idle timeout to 20 seconds, within Portia's default 30-second stop
timeout. Fitz builds with the earlier 300-second default need
`FITZ_KV_IDLE_TRANSACTION_TTL_SECS=20` explicitly.

`ApplicationFixture` provides broker-free outbound transports via `InMemoryRequestTransports`. Tests
can inspect accepted queue publications and current schedule definitions. Its remote sender
enters a fresh receiver scope and runs the ordinary request pipeline. Use broker integration tests
for notification delivery, reservations, schedule firings, and unknown transport outcomes.

## Lease boundaries

Portia owns projector, reactor, and bootstrap placement when a host configures `AddFitz` and
`UseFleet`. Lease loss cancels the hosted assignment. A fresh grant allows work to resume,
and the existing checkpoint and journal fences govern durable writes.

The fleet runner, its membership and lease adapters, and the in-memory lease substitute are
internal. In the Portia repository, direct callers are the framework and its tests. For
application-owned leases, inject `IFitzClientAccessor` into an infrastructure adapter and
use `Client.Lease`. Own the lease lifecycle and any durable write fencing in that adapter.

## Send RPC requests

Declare `[RequestTransport("callable")]`, `RequestRoute`, and the stable `Discriminator`
on the unary request contract. A receiving host chooses that contract with
`AddRpcRoute<TRequest>()`. Portia checks the handler, composed actor policy, and serializers
before opening the configured routes. Direct consumers can pass the exact request types to
`FitzRpcRequestServer.RegisterRequestsAsync` for the same batch validation. Custom serializers
own the request and outcome formats they implement. The typed sender checks the generated RPC
capability before sending.

Use `SendAsync` for requests without a value and `SendForResultAsync` for requests
that return one. Both operations return a transport outcome. A completed outcome
contains the handler's result, including business refusals.

```csharp
var outcome = await sender.SendForResultAsync<TRequest, TResult>(request, ct: ct);
```

Fitz resolves the route from the request contract and uses the request tenant when the
contract has one. Supply undetermined route segments through `RemoteRequestOptions.RouteValues`.
The same options object can carry a credential for the receiver to validate and logical
`Metadata` for a retry. Use `SendChildAsync` or `SendChildForResultAsync` with the parent
execution to derive causation and correlation and forward its validated credential. An explicit
credential overrides it, and the receiver validates either credential before dispatch.

A confirmed non-dispatch means the handler did not run for that send. A forwarded cancellation
signal and an unknown outcome both leave the business effect unresolved. Reconcile the effect
before retrying a request that can commit changes.

## Events and KV durability

Event batches commit with `StreamCommitMode.Sync`. `FitzKvProjectionStore`, `UseKvCheckpoints`, and
`UseKvTenantSnapshots` default to `KvDurability.Buffered` and allow explicit `KvDurability.Sync`.
`UseOperations` uses synchronous commits for its operational journal and reactor checkpoints;
see [processor operations](operations.md).

Buffered projection commits keep model writes and their checkpoint atomic, but recent buffered KV
state can be lost after a broker crash. Rebuild derived data from events and make reactor effects
safe to replay.
See [projectors and reactors](projectors-and-reactors.md#fitz-kv-persistence) for repository wiring.

## Migrate request notices

Portia removed the generic Fitz request-notice sender and worker. Accounts and the packed sample
consumers use no request-notice contracts. The repository's notice-only transport tests migrate
to native signals. Request dispatch tests use the retained queue and schedule contracts.

- For an optional signal such as cache invalidation, publish app-owned bytes through
  `IFitzClientAccessor.Client.Notice.PublishAsync` and subscribe with `SubscribeAsync`.
  An offline subscriber can miss a signal. The application owns the signal payload and
  subscriber behavior.
- For work that each subscriber must handle independently, give each subscriber a queue
  contract and a concrete route. Publish one request per recipient through `IRequestQueuePublisher`.
  Keep each recipient's logical request identity across retries and let the queue worker validate
  the credential and authorize the request at execution. The application owns the durable fan-out
  intent and reconciliation if it needs crash recovery.

Replace the publisher and subscribers before removing the old request declaration and worker
configuration. Fitz event-store wakeups still resume the processor from durable progress after
reconnect or overflow.

## Queue publication options

Pass `RequestQueueOptions` to `EnqueueAsync` when a request needs routing, a credential, or delivery controls:

```csharp
await publisher.EnqueueAsync(command, new RequestQueueOptions(Delay: TimeSpan.FromSeconds(30), TtlHours: 24)
{
    RouteValues = routeValues,
    ActorToken = actorToken
}, ct);
```

`Delay` is a nonnegative whole-second duration. `TtlHours` is a positive `u32` count of hours;
omitting it leaves the broker's configured message lifetime in effect. Portia sets no per-message
TTL by default. The lifetime starts at publication and includes the initial delay. Reservation,
NACK, and redelivery do not restart it. Use the `Metadata` option to preserve an existing logical
identity. `EnqueueChildAsync` derives causal metadata and inherits the validated credential from
its parent. Set `ActorToken` on the options when the child needs an explicit credential.

The provider must support requested options; it cannot silently drop a nondefault delay or TTL.
Fitz negotiates the TTL capability with the broker. Native broker message and DLQ retention
configuration remain broker-owned.

## Retry failed deliveries with NACK

When Portia abandons incomplete queue processing, Fitz uses native NACK to release the live
reservation with a visibility delay. Configure the delay through ordinary queue runner options:

```csharp
services.Configure<QueueRunnerOptions>(options =>
    options.RetryDelay = TimeSpan.FromSeconds(10));
```

`RetryDelay` must be nonnegative and expressed in whole seconds. Null uses the consumer's configured
visibility timeout; zero makes the message eligible for immediate redelivery. With the default
null delay, unsupported NACK falls back to reservation expiry. An explicitly selected delay
requires provider support and fails when it cannot be honored. Other NACK failures remain
processing failures. Lost reservations and failed acknowledgments are not NACKed.

A successful NACK means the delivery was released for broker-owned handling. It does not record
a business rejection or establish completion. Persist an authoritative business outcome and return
`Result.Success` once that outcome's required work is complete; failed processing remains retryable.

## Queue retry limits

The broker leaves reservation retries unlimited by default. Set `FITZ_QUEUE_MAX_ATTEMPTS` on the
broker to a positive `u32` value (1 through 4294967295) to configure its reservation limit and
best-effort dead-letter behavior. Invalid values stop the broker during startup. The setting
applies to every queue and is independent of Portia's `QueueRunnerOptions.TerminalAttempt`.

The .NET reserved-item contract exposes no durable attempt count. Fitz deliveries report
`QueueInvocation.Attempt` as `0` and `SupportsDurableAttempts` as `false`; Portia rejects a positive
`TerminalAttempt` for Fitz workers.
Use the broker setting to select broker retry policy; Portia adds no duplicate attempt counter.
See the [broker queue contract](https://github.com/cntryl/fitz/blob/main/docs/clients/spec/queue-rpc.md#retry-limit-and-dead-letters).

## Declare RPC exposure

Call `AddRpcRoute<TRequest>()` from the Fitz worker composition for each request to serve.
The host requires a local handler, a generated callable descriptor, and a composed actor policy.
The route, discriminator, and result shape come from the request contract. Each worker checks
the decoded request's exact type and the concrete delivery route before dispatch. Other callable
handlers stay available to the local bus. Fitz connection setup also registers the outbound sender.

Replace `AddRpcWorkers()` with the explicit route selections. If you host a
`FitzRpcRequestServer` directly, pass the exact request types to `RegisterRequestsAsync` or
register each request through the typed `RegisterAsync` method. Keep the returned
registration alive while serving the route.

## Declare queue exposure

Declare `[RequestTransport("queue")]` on the request contract. Use `AddQueueRoute<TRequest>()`
in the Fitz worker composition and select an actor policy for the
request. The worker uses the request's declared route, generated contract, and configured
serializer. A registered handler becomes callable from that queue only after the worker host
selects it. Workers check the selected contract against each delivery's concrete route. A delivery
can reach a worker through an overlapping subscription and still uses the request's own route
and tenant declaration.

## Queue acceptance and crash recovery

Fitz acknowledges queue operations without waiting for background persistence. This keeps broker
storage flushes off the response path and makes queue delivery best effort across crashes. A crash
can lose an accepted request. Losing an acknowledgment can cause redelivery, so consumers must
tolerate duplicates. Choose this path when the work can be dropped or regenerated. When an
obligation must survive a crash, commit it as an application event and drive the required work from
that stream with a reactor. If you also enqueue work for latency, keep recovery tied to the event
and use the same business operation identity when regenerating a delivery.

Portia's asynchronous HTTP `202` receipt confirms enqueue acceptance and gives callers the request
ID. It carries the same crash-recovery tradeoff when Fitz is the queue provider. Authoritative
business outcomes determine completion, including rejection, compensation, or intervention when a
participant refuses work. See the [broker persistence contract](https://github.com/cntryl/fitz/blob/main/docs/clients/spec/queue-rpc.md#queue-domain-work-delivery-with-best-effort-persistence).

## Schedule declared work

Declare both `[RequestTransport("schedule")]` and `[RequestTransport("queue")]` on a scheduled
request. Define durable cron schedules in shared setup. Worker hosts check both capabilities and
upsert definitions sequentially during startup. Register the scheduled actor validator and queue
handoff on the schedule worker.

```csharp
services.AddScoped<IScheduledRequestActorValidator, AccountScheduledActorValidator>();
services.AddScoped<IScheduledRequestQueueHandoff, AccountScheduleQueueHandoff>();
services.AddPortia()
    .AddRequestSchedule(new ReconcileAccounts(),
        new RequestScheduleOptions(new RequestScheduleSpec("0 */5 * * *"),
            RequestActor.CreateSystem("account-scheduler")))
    .AddFitz(configuration.GetSection("Fitz"), fitz => fitz.AddQueueRoute<ReconcileAccounts>())
    .AddWorkers();
```

`AddRequestSchedule` declares desired state. Commands and reactors can use `ScheduleChildAsync`
to carry causal metadata from the parent. `ScheduleAsync` and `EnsureAsync` both take
`RequestScheduleOptions`. Supply an explicit system identity with one authenticated subject and
issuer. The durable definition carries these two identity values. The worker approves the identity
again before every firing. Fitz uses the resolved concrete route as the schedule and cancellation
identity. Reapplying an identical definition with `EnsureAsync` keeps its firing cursor.
Changing the definition at the same route uses Fitz's native last-write-wins upsert. Removing a declaration does
not cancel it: explicitly call `IRequestScheduler.CancelAsync` with the concrete route. Use the shared
`IFitzClientAccessor.Client.Schedule` from an explicit adapter for listing and administration.
A durable schedule definition produces live, non-backlogged Fitz firing deliveries. Fitz queues
add reservations, acknowledgment and redelivery, with best-effort persistence in Fitz.
Applications that require crash-safe work admission need durable intent and recovery independent
of queue acceptance; see [queue acceptance and crash recovery](fitz.md#queue-acceptance-and-crash-recovery).

Query `GetProcessorStatus` with the exact schedule route to see completed and lost counts,
the last confirmed queue handoff, and the worker observation ID.
An observation covers firings seen by
that worker process. Counts reset on restart, and a missing observation gives no evidence about
other workers. Each worker retains exact counts for configured routes and the first 1,024 additional
dynamic routes. Further routes contribute only to totals and metrics. Readiness flags this with
`schedule_routes_truncated`. Metrics report firing counts via
`portia.schedule.firing.count` and the last success in Unix seconds via `portia.schedule.last_success.time`.
Both label startup declarations by their ordinal in registration order and use `unclassified`
for other firings. Schedule metric labels omit raw routes and tenant IDs.

### Hand off single schedule firings to a queue

The scheduled actor validator approves the identity before the handoff runs. The handoff receives
the request, fired route, route values, approved principal, and logical request metadata. For a
Fitz queue, call `IRequestQueuePublisher.EnqueueAsync` with the carried route values and metadata
and the application's usual actor token. The queue worker authenticates the token and authorizes
request execution through its normal pipeline. A handoff can also use a queue provider selected
by the application. Return from the handoff after acceptance is confirmed. A scheduled
`IIdentifiedRequest` retains the same [operation identity](request-identities.md) across firings.
Other requests receive a fresh request ID per firing.

Queue handoffs run in fresh scopes and require both worker and queue capacity. The schedule
worker registers `fitz.queue` before applying fleet hints, including for dynamically created
schedules. A Fitz queue-full response reduces that dependency's concurrency target while leaving
the worker target intact. For a different queue provider, call
`fitz.UseScheduleQueueDependency("orders-queue")` on the Fitz builder. Use the same stable name
in `WorkloadOptions.Dependencies` for other workloads sharing that provider.

Each listener shares up to 32 deferred slots between validation retries and handoffs, capped
by the worker's concurrency ceiling. The reader can hold one more firing while waiting for a
slot. A subscription failure leaves that bounded set of deferred tasks running. The hosted
listener resubscribes with the same capacity. A sustained burst can still exhaust Fitz's live
delivery buffer before work reaches the queue.

#### Replace direct or broadcast definitions

Inventory persisted schedules with the managed Fitz schedule client. Add the queue handler, actor
validator, and handoff before replacing a definition. Use the same logical operation identity when
reconciling a firing already issued by the old definition. An acknowledged request or a durable
application outcome determines whether the caller must resume it.

Use `EnsureAsync` to replace the definition at the original route. When moving routes, cancel the
old definition, reconcile issued firings, then enable the replacement. For a prior broadcast use
case, give each independent recipient its own queue request and durable operation identity.
The worker reports older direct envelopes as unsupported and records them as lost before dispatch.

#### Acceptable loss and what the worker reports

- **Before receipt.** A cron occurrence can be missed when no listener is available, a connection
  drops, or the live buffer overflows. Fitz keeps the schedule definition and continues with future
  occurrences. Missed notifications have no replay and are outside Portia's per-firing loss counts.
- **After receipt, before confirmed acceptance.** Identity rejection drops the firing. Transient
  validation failures retry off the read loop. Once validated, a firing gets one publication
  attempt while the listener runs. Shutdown can interrupt pending work. An enqueue
  error or unknown acknowledgment counts as `lost` in `GetProcessorStatus`. An unknown
  acknowledgment can follow a successful publication, so the handler may still run. A queued
  schedule has no inline dispatch path.
- **After confirmed acceptance.** `GetProcessorStatus` counts the firing as `completed` at queue
  acceptance. The queue worker reports handler completion separately. Fitz's queue redelivery and
  [best-effort persistence](#queue-acceptance-and-crash-recovery) apply from this point.

Applications that require every occurrence to produce work need committed intent, recovery, and
stable business operation identities. Roll out queue-capable schedule workers before enabling
handoff on definitions they share.
