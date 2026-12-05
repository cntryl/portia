# Fitz integration

`Cntryl.Portia.Fitz` supplies event storage, KV-backed projection and checkpoint stores, and
request transports. Use the client versions declared in [Directory.Packages.props](../Directory.Packages.props)
with a compatible Wire 3 broker. Local integration, example, benchmark, and crash-durability
fixtures use `ghcr.io/cntryl/fitz:latest` by default. Set `FITZ_TEST_IMAGE` to use a different image.

See [application setup](application-setup.md) for registration and worker hosting.
Broker storage and protocol upgrades follow the [broker migration guide](https://github.com/cntryl/fitz/blob/main/docs/operations/migration-guide.md).

## Provider replacement points

`AddFitz` and `UseFitzClient` register portable defaults with `TryAdd`. Register a replacement before
calling either method. Replacing one capability leaves the other defaults available. Choose
route-specific projection, checkpoint, tenant snapshot, and operations stores explicitly. Select
managed request workers by transport when a host supplies a different inbound consumer.

| Capability | Application contract and delivery |
| --- | --- |
| Workload coordination | `IWorkloadCoordinator` controls placement and checkpoint fencing. Fitz uses renewable leases tied to live sessions. |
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

`ApplicationFixture` provides broker-free outbound transports via `InMemoryRequestTransports`. Tests
can inspect accepted queue and notice publications and current schedule definitions. Its remote sender
enters a fresh receiver scope and runs the ordinary request pipeline. Use broker integration tests
for notification delivery, reservations, schedule firings, and unknown transport outcomes.

## Events and KV durability

Event batches commit with `StreamCommitMode.Sync`. `FitzKvProjectionStore`, `UseKvCheckpoints`, and
`UseKvTenantSnapshots` default to `KvDurability.Buffered` and allow explicit `KvDurability.Sync`.
`UseOperations` uses synchronous commits for its operational journal and reactor checkpoints;
see [processor operations](operations.md).

Buffered projection commits keep model writes and their checkpoint atomic, but recent buffered KV
state can be lost after a broker crash. Rebuild derived data from events and make reactor effects
safe to replay.
See [projectors and reactors](projectors-and-reactors.md#fitz-kv-persistence) for repository wiring.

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

## Host a manual transport consumer

Applications that deliberately own individual consumers can construct `FitzRpcRequestServer`,
`FitzRequestQueueConsumer`, and the low-level runners directly. Do not combine manual hosting
with `AddRequestWorkers()` for the same routes.

Queue and notification hosting create a scope for each delivery, including nested
dispatch, and dispose it on completion, failure, or cancellation. `AddFitz(...)`, or
`UseFitzClient(fitz)` when the application owns the client as here, registers the request
deserializer and the `RequestTransportCatalog` that checks each request's declared transport:

```csharp
services.AddSingleton<IRequestQueueConsumer>(provider => new FitzRequestQueueConsumer(
    fitz.Queue, provider.GetRequiredService<IRequestDeserializer>(),
    "queue://consumer/business/account-id", provider.GetRequiredService<RequestTransportCatalog>()));
services.AddPortiaQueueRunner();
```
