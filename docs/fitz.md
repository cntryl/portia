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
| Workload coordination | Fitz places shards through renewable leases tied to live sessions. It registers `IWorkloadPartitionCoordinator`, which gives each worker whole shards to dispatch. An application can register its own `IWorkloadCoordinator` instead. |
| Streams | `IEventStore` provides ordered committed events, expected positions, and unknown commit outcomes. |
| KV | Use the existing projection, checkpoint, tenant snapshot, and operations contracts. An application's repository owns native query semantics. Transactional projectors commit model writes and their checkpoint together. |
| Queues | `IRequestQueuePublisher` and `IRequestQueueConsumer` expose typed work. Fitz acceptance is best effort across crashes. Use durable intent and stable operation IDs for required work. |
| Notices | `INoticeRequestSender`, `IRequestNotificationConsumer`, and event wakeups provide live notification. Processors read committed events to recover after a missed wakeup. |
| RPC | `IRemoteRequestSender` distinguishes completed requests, confirmed non-dispatch, and unknown outcomes. |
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
can inspect accepted queue and notice publications and current schedule definitions. Its remote sender
enters a fresh receiver scope and runs the ordinary request pipeline. Use broker integration tests
for notification delivery, reservations, schedule firings, and unknown transport outcomes.

## Events and KV durability

Event batches commit with `StreamCommitMode.Sync`. `FitzKvProjectionStore`, `UseKvCheckpoints`, and
`UseKvTenantSnapshots` default to `KvDurability.Buffered` and allow explicit `KvDurability.Sync`.
[Choose reactor checkpoint durability](operations.md#choose-reactor-checkpoint-durability)

Buffered projection commits keep model writes and their checkpoint atomic, but recent buffered KV
state can be lost after a broker crash. Rebuild derived data from events and make reactor effects
safe to replay.
See [projectors and reactors](projectors-and-reactors.md#fitz-kv-persistence) for repository wiring.

## Filtered processor reads

Portia derives Fitz stream filters from generated reactor and projector handlers. It excludes
an event only when the broker recognizes its exact registered discriminator and schema version
and the processor cannot handle that type. Untagged records and unknown versions reach ordinary
deserialization. Brokers that lack filtering support use ordinary reads. Versioned projectors verify
retained history before preparing a rebuild and can use filtered reads during replay. A filtered range
separates contiguous handler groups. All groups in the page share one projection transaction.

Processors share exclusion clauses in memory. Fitz .NET 4.7.3 registers a filter on first use when
the broker negotiates Wire 3 capability 7 (`stream_read_filter_ref`). Later reads on that session can
send a short reference while the filter is cached. After reconnect, the client registers the filter
again. A broker without the capability or with a full registration quota receives the inline filter.
The cache defaults to 256 entries and 16 MiB per client. For a larger working set, pass a
`ClientConfig` to `AddFitz` and size `MaxStreamReadFilterCacheEntries` and
`MaxStreamReadFilterCacheBytes` alongside the broker quotas and worker memory budget. Set the entry
limit to zero to send inline filters on every read.
[Broker filter quotas and large-workload preset](https://github.com/cntryl/fitz/blob/9e770e1e3e4ab291f04a004afec4a5b4318bb7fb/docs/operations/resource-limits.md#stream-read-filters) ·
[Portia request-size issue](https://github.com/cntryl/portia/issues/838) ·
[Fitz protocol](https://github.com/cntryl/fitz/issues/851) ·
[Fitz .NET client](https://github.com/cntryl/fitz-dotnet/issues/175)

For both full and filtered reads, Fitz stores the last scanned record's identity with the
checkpoint. This includes a trailing unrelated event and the last record of a successful
reactor prefix. Before resuming, Portia checks the recorded position against the source.
A missing receipt or a changed record stops a resumed pass before it can advance.
Projection rows, source evidence, and progress share one transaction. Reactors commit their
progress after the effects succeed.
A filtered range separates reactor handler calls. If a group fails, the page can replay with
the same effect IDs.

## Connections

Fitz serves the requests of one connection in order, so a slow request holds up those behind it.
`AddFitz(configuration)` and `AddFitz(ClientConfig)` open at most two connections in each process:

| Process | First connection | Second connection |
| --- | --- | --- |
| Worker that coordinates a fleet | Everything else | Membership, shard leases, and owner probes |
| Any other process, such as an API | Everything else | Event writes, once it is open |

The second connection keeps lease renewals on time in a worker, and keeps queries from waiting behind
event commits in an API. It does not make event writes faster.

The first event write asks for that connection in the background and does not wait for it. Event writes use
the first connection until the second one is open, and again whenever it is not. A broker that refuses the
second connection, for example at its connection limit, therefore costs no writes: queries wait behind
commits as they would with one connection. Portia logs a warning and tries again after a delay that grows
to a minute.

`AddFitz(client)` uses only the `FitzClient` you supply, plus one for coordination if you call
`UseCoordinationClient`. An application that calls `RemoveRequiredDependency("fitz")` connects Fitz
itself, so Portia opens no second connection there.

## RPC concurrency

Each worker process runs up to 16 calls of one request type together. Every callable request type has
its own limit, and more processes add more capacity. Change the limit for every request handler with
`UseRpcConcurrency`, from 1 to 1,024:

```csharp
builder.Services.AddPortia()
    .AddFitz(configuration, fitz => fitz.AddRpcWorkers().UseRpcConcurrency(8));
```

Each call has its own service scope, so handlers can overlap in the same way as HTTP requests. Shared
singletons must be safe to use from several calls. Calls to one request type can finish out of order.
Use `UseRpcConcurrency(1)` if a handler must not overlap itself within a process. Other processes still
serve the same request type, so protect a business rule with an aggregate, not with this limit.
Processor status endpoints always serve one call at a time.

### Handlers that send RPC calls

A process can have 62 outgoing RPC calls open on its application connection. Fitz allows 64 requests in
flight, and the client keeps two back for other work. Each call holds its place until the reply arrives.
Queue reservations that are waiting for work use the same 62 places.

If handlers fill every place while the handlers they call also need to send a call, none of them can
finish and all of them time out. To prevent this, count the request types whose handlers send RPC calls
and multiply by the limit. Keep the result below 62, and leave room for queue workers and for calls sent
from elsewhere in the process. Count a handler that sends several calls at once that many times. The
default leaves room for three such request types. Lower the limit if you have more, or serve them from
separate processes.

If you set `AsyncHandlerOptions.MaxConcurrency` on the Fitz client, all RPC workers on the connection
share that total. One slow request type can then hold up the others, and a handler that calls another RPC
on the same connection can wait for a place that it holds itself. Leave that option unset unless you need
a total for the whole process.

### Stopping a worker

When a worker stops, Fitz ends its running calls at once, and callers get an error while the handlers may
still finish. `SendWithOutcomeAsync` reports `OutcomeUnknown`, and `SendAsync` throws. This can affect
every running call, up to the limit for each request type. Calls that have not started wait for another
worker that serves the same type. Retry with the same request identity, and only when the work is safe
to repeat.

## Queue publication options

Use `EnqueueWithOptionsAsync` when a request needs an initial delay or per-message lifetime:

```csharp
await publisher.EnqueueWithOptionsAsync(command, routeValues, actorToken,
    new RequestQueueOptions(Delay: TimeSpan.FromSeconds(30), TtlHours: 24), ct);
```

`Delay` is a nonnegative whole-second duration. `TtlHours` is a positive `u32` count of hours;
omitting it leaves the broker's configured message lifetime in effect. Portia sets no per-message
TTL by default. The lifetime starts at publication and includes the initial delay. Reservation,
NACK, and redelivery do not restart it. The explicit-metadata and parent-context overloads preserve
the request's existing logical identity and causal chain.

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

Declare durable cron schedules in the same shared setup. They remain dormant in API-only hosts
and are upserted sequentially whenever a host that calls `AddWorkers()` starts:

```csharp
services.AddPortia()
    .AddRequestSchedule(new ReconcileAccounts(), new RequestScheduleSpec("0 */5 * * *"),
        RequestRouteValues.None, RequestActor.CreateSystem("account-scheduler"))
    .AddFitz(configuration.GetSection("Fitz"))
    .AddWorkers();
```

`AddRequestSchedule` is declarative desired state; commands and reactors continue to call
`IRequestScheduler.ScheduleAsync` for causal scheduling. Fitz uses the resolved concrete route as
the schedule and cancellation identity. Reapplying an identical definition keeps its firing cursor;
changing it at the same route uses Fitz's native last-write-wins upsert. Removing a declaration does
not cancel it: explicitly call `IRequestScheduler.CancelAsync` with the concrete route. Use the shared
`IFitzClientAccessor.Client.Schedule` from an explicit adapter for listing and administration.
A durable schedule definition produces live, non-backlogged Fitz firing deliveries. Fitz queues
add reservations, acknowledgment and redelivery, with best-effort persistence in Fitz.
Applications that require crash-safe work admission need durable intent and recovery independent
of queue acceptance; see [queue acceptance and crash recovery](fitz.md#queue-acceptance-and-crash-recovery).
For scheduled work that dispatches several owner commands, use the
[scheduled reconciliation and fan-out recipe](agent-recipes.md#fan-out-scheduled-commands).

For direct dispatch, workers skip firings during sustained host pressure. When local admission is full, a
firing waits for its turn until two seconds after `PortiaWorkerOptions.StallThreshold` and is then skipped.
Each hosted listener dispatches validated direct firings in buffer order and buffers up to 32,
capped by the worker's concurrency ceiling. When that buffer is full, new direct firings count as
skipped and the listener keeps reading for queue handoffs.
Query `GetProcessorStatus` with the exact schedule route to see completed, skipped, and lost counts,
the last successful dispatch or confirmed queue handoff, and the worker observation ID.
An observation covers firings seen by
that worker process. Counts reset on restart, and a missing observation gives no evidence about
other workers. Each worker retains exact counts for configured routes and the first 1,024 additional
dynamic routes. Further routes contribute only to totals and metrics. Readiness flags this with
`schedule_routes_truncated`. Metrics report firing counts via
`portia.schedule.firing.count` and the last success in Unix seconds via `portia.schedule.last_success.time`.
Both label startup declarations by their ordinal in registration order and use `unclassified`
for other firings. Schedule metric labels omit raw routes and tenant IDs.

### Hand off single schedule firings to a queue

Set `EnqueueOnFiring` on a schedule using `RequestScheduleDeliveryMode.One`, the default. The
request must implement both `ISchedulable` and `IQueuable`. Register both transports in the request
catalog and the application's `IScheduledRequestQueueHandoff` on the schedule worker. Fitz and the
in-memory scheduler check both capabilities before replacing an existing definition.

```csharp
services.AddScoped<IScheduledRequestQueueHandoff, AccountScheduleQueueHandoff>();
services.AddPortia()
    .AddRequestSchedule(new ReconcileAccounts(),
        new RequestScheduleSpec("0 */5 * * *") { EnqueueOnFiring = true },
        RequestRouteValues.None, RequestActor.CreateSystem("account-scheduler"))
    .AddFitz(configuration.GetSection("Fitz"))
    .AddWorkers();
```

The scheduled actor validator approves the identity before the handoff runs. The handoff receives
the request, fired route, route values, approved principal, and logical request metadata. For a
Fitz queue, call `IRequestQueuePublisher.EnqueueAsync` with the carried route values and metadata
and the application's usual actor token. The queue worker authenticates the token and authorizes
request execution through its normal pipeline. A handoff can also use a queue provider selected
by the application. Return from the handoff after acceptance is confirmed. A scheduled
`IIdentifiedRequest` retains the same [operation identity](request-identities.md) across firings.
Other requests receive a fresh request ID per firing.

Queue handoffs run in fresh scopes and require both worker and queue capacity. The schedule worker
registers `fitz.queue` at startup, including for dynamically created schedules. A Fitz queue-full
response reduces that dependency's concurrency target while leaving the worker target intact. For a
different queue provider, call
`fitz.UseScheduleQueueDependency("orders-queue")` on the Fitz builder. Use the same stable name
in `WorkloadOptions.Dependencies` for other workloads sharing that provider.

Each listener shares up to 32 deferred slots between validation retries and handoffs, capped
by the worker's concurrency ceiling. The reader can hold one more firing while waiting for a
slot. A subscription failure leaves that bounded set of deferred tasks running. The hosted
listener resubscribes with the same capacity. A sustained burst can still exhaust Fitz's live
delivery buffer before work reaches the queue.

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
