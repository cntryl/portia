# Performance and scaling

These measurements describe this checkout, not a promise about another application or machine.
They were recorded on 2026-09-10 and refreshed on 2026-09-12 on an Apple M5 (10 physical
cores), macOS Tahoe 26.6.2 (25G83), .NET SDK 10.0.400, and .NET 10.0.11 Arm64 RyuJIT.
BenchmarkDotNet used its `ShortRun` job except for the deliberately bounded large-history run.

Reproduce the measurements from the repository root:

```sh
dotnet build Portia.slnx --configuration Release
dotnet run --configuration Release --no-build --project bench/Portia.Benchmarks -- \
  --filter 'Cntryl.Portia.RequestDispatchBenchmarks.*' --job Short
dotnet run --configuration Release --no-build --project bench/Portia.Benchmarks -- \
  --filter 'Cntryl.Portia.AggregateRepositoryBenchmarks.Hydrate' --job Short
dotnet run --configuration Release --no-build --project bench/Portia.Benchmarks -- \
  --filter 'Cntryl.Portia.LargeAggregateRepositoryBenchmarks.Hydrate'
dotnet run --configuration Release --no-build --project bench/Portia.Benchmarks -- \
  --filter 'Cntryl.Portia.ProcessorDispatchBenchmarks.*' --job Short
dotnet run --configuration Release --no-build --project bench/Portia.Benchmarks -- \
  --filter 'Cntryl.Portia.HttpBindingBenchmarks.*' --job Short
dotnet run --configuration Release --no-build --project bench/Portia.Benchmarks -- \
  --filter 'Cntryl.Portia.DomainEventSerializationBenchmarks.*' --job Short
dotnet run --configuration Release --no-build --project bench/Portia.Benchmarks -- \
  --filter 'Cntryl.Portia.ReactorDispatchBenchmarks.*' --job Short
```

Short runs are useful for guarding a focused change but have wider confidence intervals than a
full benchmark campaign. Compare before and after in the same session and do not turn these values
into xUnit timing assertions.

For analyzer, code-fix, and source-generator qualification, see the proposed
[compiler tooling benchmark design](compiler-benchmarks.md).

## Measured hot paths

Measure a representative business path in its deployment environment and record the workload,
latency, throughput, and projection lag. Use the [journal and worker recovery benchmark](operational-worker-benchmark.md)
when evaluating journal cost, backlog catch-up, or recovery time.

Request dispatch now reuses one typed request context and a cached pipeline plan while enforcing
single-use continuations. The same-session comparison was:

| Pipeline | Before | After | Allocation before | Allocation after |
|---|---:|---:|---:|---:|
| No behaviors | 113.10 ns | 90.10 ns | 48 B | 0 B |
| One behavior | 157.29 ns | 128.94 ns | 224 B | 216 B |
| Five behaviors | 416.08 ns | 310.86 ns | 992 B | 216 B |
| One asynchronously yielding behavior | - | 1.95 us | - | 984 B |

The one- and five-behavior means fell 18% and 25%, respectively. Five-behavior allocation fell
78%, and the no-behavior path became allocation-free. The yielding case makes the asynchronous
path visible instead of allowing a synchronous-only optimization to look complete.

Aggregate hydration retains a complete validation pass before applying anything. The aggregate
pre-sizes its permanent event-ID set from that validated batch rather than repeatedly growing it:

| History | Before | After | Allocation before | Allocation after |
|---|---:|---:|---:|---:|
| 32 events | 2.403 us | 2.401 us | 3,336 B | 2,424 B |
| 512 events | 37.145 us | 33.225 us | 57,128 B | 23,752 B |
| 10,000 events | - | 2.417 ms | - | 1.40 MB |
| 100,000 events | - | 22.978 ms | - | 12.06 MB |

The large-history measurements predate the event-ID capacity change and are retained to show the
linear replay shape, not as updated allocation figures. That job uses one invocation per iteration
so pilot selection cannot create multi-gigabyte temporary allocation; its values are measured, not
extrapolated.

Processor dispatch has an important semantic tradeoff:

| Processor, 512 events | Before | After | Allocation before | Allocation after | Commit boundary |
|---|---:|---:|---:|---:|---|
| Batch of one event | 90.46 us | 70.19 us | 102,600 B | 37,192 B | Once per event |
| `IBatchProjectorHandler<T>` | 12.60 us | 12.65 us | 12,864 B | 12,864 B | Once per bounded batch |

These rows were measured before projectors moved to the single batched path; they show how commit
frequency drives cost. A projector always commits a bounded batch, so the batch size is the
atomic data-and-checkpoint boundary. Choose `IBatchProjectorHandler<T>` for high-volume processing
when the store can atomically commit the whole bounded batch. A batch reduces framework and
persistence overhead but does not make external effects transactional.

Projector identity and immutable handler context are now created once per pass. This removes
per-commit reconstruction without changing the storage transaction or checkpoint boundary.

Reactor execution had a separate allocation source: every triggering event copied and revalidated
the same system principal. The runner now validates one private snapshot per pass, while every
public `context.Actor` access still returns an isolated copy:

| Reactor, 512 events | Before | After | Allocation before | Allocation after |
|---|---:|---:|---:|---:|
| `IReactorHandler<T>` | 423.38 us | 306.52 us | 420.82 KB | 69.34 KB |
| `IBatchReactorHandler<T>` | 392.75 us | 230.01 us | 352.95 KB | 53.36 KB |

The batch timing comparison is directional because its three-iteration ShortRun had a wide spread;
the allocation reduction was deterministic. Real reactor effects normally dominate these framework
figures.

Domain-event envelopes avoid intermediate JSON object trees on the exact-version path. Upcasting
still materializes a mutable `JsonObject` only when an old payload actually needs transformation:

| Operation | Payload | Before | After | Allocation before | Allocation after |
|---|---:|---:|---:|---:|---:|
| Serialize | 16 B | 1.792 us | 0.731 us | 1,584 B | 1,224 B |
| Serialize | 256 B | 1.979 us | 0.764 us | 2,064 B | 1,704 B |
| Serialize | 4 KiB | 3.563 us | 1.729 us | 9,744 B | 9,384 B |
| Deserialize | 16 B | 3.301 us | 1.802 us | 2,240 B | 840 B |
| Deserialize | 256 B | 3.146 us | 1.964 us | 2,960 B | 1,320 B |
| Deserialize | 4 KiB | 5.927 us | 3.108 us | 14,480 B | 9,000 B |

HTTP benchmarks parse `JsonDocument` during setup, so the warm cases isolate generated member
binding and metadata lookup:

| Binding shape | Mean | Allocation |
|---|---:|---:|
| Default metadata | 58.09 ns | 0 B |
| Property converter | 63.20 ns | 32 B |
| Property number handling | 55.52 ns | 0 B |
| Mixed 20-member request | 1.838 us | 0 B |
| Cold property-converter metadata with fresh options | 5.294 us | 9,217 B |

The converter's 32 B is its string value, not an options clone. The cold diagnostic uses a new
application-options identity for every invocation; the warm converter path is about 84 times
faster and no longer allocates a derived `JsonSerializerOptions` per member. Cache entries are
weakly keyed by the application's options instance, so one application configuration neither
roots nor contaminates another.

## Runtime scaling model

A per-tenant registration creates one logical workload for every active tenant. With `N` tenants
and `M` per-tenant processors there are `N x M` workloads, but the broker cost does not scale with
that product:

- `MultiTenantRunner.RunAsync` limits concurrent synchronous tenant-start callbacks to
  `MultiTenantRunnerOptions.MaximumConcurrentStarts` (processor count, capped at eight, by default).
  It releases a slot when a callback returns its workload task, so tenant scopes and synchronous
  workload setup arrive in a bounded burst without tying up a slot for each workload's lifetime.
  This long-lived callback API keeps one runner task and cancellation source per tenant. Portia's
  workload service uses the membership observer instead: one control task updates tenant identity
  groups without a tenant runner task or cancellation source per tenant. Both runner paths retry
  transient cursor creation and watch failures after the configured restart interval.
- The single-process coordinator reuses its hash-based workload membership set while an immutable
  snapshot instance remains unchanged. It rebuilds the set when membership changes, so ordinary
  reconciliation does not allocate one full-size membership set every second.
- Single-process workload callbacks use bounded synchronous startup admission. Its default is
  processor count capped at eight; configure `UseSingleProcessWorkloads(maximumConcurrentStarts: ...)`
  for a smaller or larger burst. Pending starts keep only their identities until a slot opens.
  Reconciliation continues while startup slots are busy so removed workloads leave the queue.
- Per-tenant workload snapshots share each active tenant's identity array. A membership update copies
  references to tenant arrays instead of flattening every workload identity into another large array.
- Dispatch lookup stores registrations once and tracks active tenants once, so its additional entries
  scale with registrations plus tenants instead of duplicating one lookup entry per tenant workload.
- Ownership uses `ShardCount` shard leases (256 by default), not one lease per workload, and new
  shard acquisitions are spread over reconciliations (`MaxAcquisitionsPerReconciliation`). Each
  worker keeps at most four acquisition requests in flight, leaving capacity for lease renewals.
- Each worker builds shard workload buckets on demand and releases them when shard supervisors stop.
  A worker retains buckets only for the shards it supervises. A membership change refreshes those
  buckets in one scan of the snapshot. If a revoked workload reappears, it waits for its prior
  callback to exit while other workloads on the shard can start.
- Each worker limits concurrent workload starts across its shards to its available processor count.
  A start returns its slot as soon as the workload enters asynchronous execution, keeping large
  ownership changes from queueing every workload callback ahead of lease renewal work.
- Each worker holds one event subscription per owned tenant realm. A subscribed workload passes
  only when woken, after a reconnect or overflow gap, or on its jittered `BackstopInterval` sweep
  (10 minutes by default); `PollInterval` applies only without a subscription.
- A worker shares `PortiaWorkerOptions.MaxConcurrentPasses` (64 by default) across processor passes,
  journal acquisition, and bootstrap attempts. [Dependency targets](workload-execution-design.md#dependency-admission)
  adapt below the ceiling. Woken passes get priority for up to eight consecutive admissions
  when ordinary work is eligible.
- Status RPC endpoints are registered per shard, not per workload.
- With the operational journal, an idle healthy workload does not acquire its journal document;
  it acquires before its first batch, or at once when the journal records failures, a block, an
  interrupted attempt or a repair.

Measured with the pattern-scale benchmark (`Portia.Benchmarks.dll pattern-scale`, 215 projectors
and 258 reactors per tenant, one local broker): 1,000 tenants (473,000 workloads) on 8 workers
become active in about 25 s, then idle at about 90 broker requests/s with append-to-all-handlers
latency of p50 53 ms and p95 93 ms; killing a worker moves its shards in about 2 s. Cold start costs
one pass per workload (about four requests, mostly the checkpoint's read-only KV transaction), so a
large fleet's first minutes are bounded by broker throughput, and events for a workload whose first
pass has not run yet wait for it. Every pass still gets a fresh dependency-injection scope.
The fleet benchmark reports time to all workloads owned and time to all workloads ready. Its
append-to-handler probes begin after readiness, and its lease expiration delta covers launch,
catch-up, idle, and wakeups before worker shutdown or an intentional kill.

Each queue runner reserves and dispatches one delivery at a time, acknowledging successful work
and leaving failures unacknowledged for the transport. Scale queue throughput with additional
processes and independently routed consumers. Portia does not expose in-process prefetch, delivery
parallelism, or a hidden workload scheduler.

`IResumableTenantDirectory` is an optional capability. `MultiTenantRunner` opens one cursor and
reuses it across watch failures, so an `EventSourcedTenantDirectory` resumes at its next in-process
offset and observes removals that occurred while disconnected. Separate cursors progress
independently. Cursor progress is not persisted across process restarts. Snapshot/watch-only
`ITenantDirectory` implementations reconcile a complete active-membership enumeration before each
live watch.

Tenant workloads that throw restart with runner- and tenant-specific jittered exponential backoff, starting at
`MultiTenantRunnerOptions.RestartInterval` and capped at 30 seconds or the larger configured base.
This spreads a large cohort of failing tenant scopes across the retry window and slows persistent
failures; directory reconnects keep the configured interval. A workload that completes normally
still restarts after the base interval with tenant-specific jitter.

Fleet admission reads at most 128 sampled peer hints per exchange. Connections with smaller Fitz
frames read single records to limit reply sizes. Large fleets exchange bounded hint batches and
converge through successive peer refreshes. Lease ownership and checkpoint fencing stay authoritative.

`EventSourcedTenantDirectory` reports each bounded read pass through
`portia.tenant_directory.operation.duration`, `portia.tenant_directory.event.count`, and
`portia.tenant_directory.active.count`. The bounded `portia.operation` tag identifies a snapshot,
live watch, or resumable cursor; `portia.phase` distinguishes the initial `replay` from later
`catch_up` passes; and `portia.outcome` distinguishes success, cancellation, interruption, and a
reader fault. Duration includes only time spent advancing the durable reader; downstream lifecycle
consumer and workload backpressure is excluded. Tenant identities, stream addresses, and cursor
values are deliberately excluded.

Use these measurements with `portia.workload.active` and `portia.processor.lag` when startup is
slow. A long successful replay whose event count grows with lifecycle history indicates replay
cost; compare its active-tenant count with workload-active growth to expose per-tenant fan-out. A
faulting pass that repeatedly stops at the same event count points to an unreadable or poison
lifecycle event. Successful catch-up passes while processor lag remains flat or rises instead point
to processor checkpoint progress, not tenant discovery. No duration by itself proves a stalled
checkpoint: confirm that event counts and processor lag fail to advance across repeated samples.
For large tenant lifecycle histories, construct `EventSourcedTenantDirectory` through
`TenantDirectorySnapshots.Create<TStartEvent,TStopEvent>` and pass a
`FitzKvTenantDirectorySnapshotStore` backed by a dedicated `kv://` base route. The store commits
the active roster as bounded chunks and publishes the lifecycle cursor in a manifest in the same
conditional KV transaction. The Fitz adapter encodes and stages one chunk at a time, avoiding a
second roster-sized buffer on the client. The reader fetches the manifest and chunks within one
read-only KV transaction, so a concurrent save cannot mix a roster from one version with the
cursor from another. The directory saves after the initial complete read pass and then after 256
further events. On restart it resumes from that cursor and catches up before it announces active
tenants. Concurrent workers save conditionally, so a stale replay cannot replace a newer snapshot.
Without a snapshot store, the directory continues to replay from the beginning.

KV projections, reactor checkpoints and tenant snapshots use buffered commits by default; event
stream commits remain synchronous. Buffered KV batches retain atomicity but may need more replay
after a crash. Each KV store exposes an explicit durability constructor for applications choosing
synchronous persistence; reactor registration also accepts `UseKvCheckpoints(route, KvDurability.Sync)`.

Normal tenant removal has one `MultiTenantRunnerOptions.TenantStopTimeout` deadline shared by
workload cancellation and the stop callback. Ignoring that deadline faults the runner with
`TenantStopTimeoutException`; host shutdown continues to use the shared `ShutdownGrace` budget.

## Persistence and delivery boundaries

Aggregate snapshots and prefix truncation are unsupported. Archiving old events is safe only when
every aggregate reader still presents the original contiguous physical offsets; renumbering a
suffix or hiding its prefix violates hydration's continuity contract. Where the domain permits,
prefer an explicit rollover to a new aggregate identity and stream.

An atomic event-store append covers one aggregate stream. Portia does not provide multi-stream
transactions, a transactional request outbox, or cross-aggregate rollback. Model cross-aggregate
workflows with events and reactors, and make every at-least-once reaction safe to replay by using a
stable effect ID or an integration-owned inbox/outbox with the target's transaction.

Terminal queue outcomes include permanent handler failure, actor-validation failure, and reaching
an explicitly configured retry limit when the transport reports a durable attempt count. Fitz's
wire protocol does not report queue attempts, so its worker rejects a positive
`QueueRunnerOptions.TerminalAttempt` at startup. An application-selected `IQueuedRequestTerminalHandler` is optional;
it observes terminal failures but cannot acknowledge them. Portia abandons terminal deliveries and leaves
redelivery and dead-letter policy to the transport. Fitz uses native NACK with visibility delay and
falls back to reservation expiry only for the default delay when NACK is unsupported. An explicit
retry delay must be supported. Direct and generic hosted runners validate
a disposable scope before enumerating the transport, and each delivery scope is rechecked. Callback effects
must tolerate replay. The Fitz adapter retains delivery ownership when terminal callback execution faults;
Portia does not claim a broker-independent durable dead-letter transaction.

Fitz exposes the broker-wide `FITZ_QUEUE_MAX_ATTEMPTS` setting as a positive `u32` value;
leaving it unset keeps reservation retries unlimited. It controls the broker's best-effort
dead-letter policy and does not supply the durable delivery-attempt count Portia would need for
its own `TerminalAttempt` threshold. Configure broker policy directly. `QueueRunnerOptions.RetryDelay`
selects NACK visibility delay: null uses the reservation timeout, zero permits immediate redelivery,
and a positive whole-second duration defers it. Publication TTL is measured from enqueue and includes
initial delay; neither NACK nor a later reservation resets that lifetime.

HTTP input is buffered in full and bounded to 10 MiB by default, including unknown-length bodies
declared for a custom `OnBind` binder. Oversize bodies return 413 before binding or dispatch. The
default binder accepts object JSON or, for scalar-only bodies, an HTML form; binary bodies need a
custom binder and are replayed from the start after bounded buffering.

## Capability matrix

| Capability | Bundled production implementation | Testing support | Application responsibility |
|---|---|---|---|
| `IEventStore` | `FitzEventStore` | `InMemoryEventStore`, `EventStoreConformance` | Implement and run conformance for another backend |
| `IProjectionStore` | `FitzKvProjectionStore` is an abstract Fitz-KV base | `ProjectionStoreConformance` | Supply the projection data operations and atomic checkpoint commit |
| `IProjectionCheckpointStore` | `FitzKvCheckpointStore` | `InMemoryProjectionCheckpointStore` | Supply durable reactor progress without Fitz |
| `IWorkloadCoordinator` | Fitz fleet coordination; `SingleProcessWorkloadCoordinator` for one replica only | `WorkloadCoordinatorConformance` | Run distributed conformance before scaling a custom coordinator beyond one replica |
| `IPermissionEvaluator` | None | `TestPermissionEvaluator` | Register the application's permission policy when any permission-protected request is selected |
| `ITenantDirectory` | `EventSourcedTenantDirectory<TStartEvent,TStopEvent>`; also supports resumable cursors | In-process fakes in the test suites | Define authoritative membership events, mapping, and registration |

Hosted startup rejects permission-protected request registrations when `IPermissionEvaluator` is
unavailable and reports those CLR types in stable order. This belongs at the composed-host boundary:
handlers and registrations can arrive from multiple feature assemblies, so no analyzer examining
one compilation can prove that the final service graph supplies an evaluator. Direct, non-hosted
composition remains available for focused tests.

`PORTIA100` and `PORTIA101` are best-effort architecture warnings, not proofs of purity or
dependency transparency. `PORTIA100` recognizes Portia dispatch/effect APIs, `HttpClient` and
`IHttpClientFactory`, `SmtpClient`, Stripe clients, EF Core contexts, ADO.NET connections, and
generated gRPC client ancestry, except an application port interface that extends `IProjectionStore` or
`IProjectionCheckpointStore`, which the projector commits through. `PORTIA112` reports a projector, reactor,
or request handler that takes a concrete projection store class instead of such a port. `PORTIA101` recognizes DI service-provider/scope dependencies and
semantic `ActivatorUtilities` calls. An application-defined gateway without one of those known
markers remains intentionally unreported and still needs architectural review. `PORTIA105` and
`PORTIA106` report only Portia's own write and dispatch APIs in request guards and authorizers:
`IRequestBus` and the other senders, the scheduler, `IAggregateWriter`, `IAggregateExecutor`, event stores,
and `IProjectionStore` or `IProjectionCheckpointStore` taken directly. Preflight often reads through an HTTP
policy service or a read-model database, so those clients, and application repositories that happen to
implement a projection contract, are not reported; `IAggregateReader` and `IDomainEventReader` remain allowed.

## Bounded processor passes

Projector and reactor workers enumerate at most `ProjectionRunOptions.MaxEventsPerPass` records per
dependency-injection scope (4,096 by default). A budget-exhausted backlog continues immediately in a
fresh scope only when the durable checkpoint advanced; a non-progressing pass falls back to the
normal notification or polling wait. Caught-up workloads retain notification and polling waits.
`MaxBatchSize` continues to control transactional batch size independently.

## Generated registration and dispatch

Shared event, JSON-context, and inferred-request registrations are emitted once per compilation.
Each generated block has a private reference identity; `PortiaBuilder.AddGeneratedRegistrations`
applies it once per builder. Another producing assembly or another service collection gets its
own initialization. Failed initialization removes the completion marker so a later call can retry.
Repeated completed blocks allocate no managed memory.

Request transport extension files contain at most 128 registration methods. Larger sets are
partitioned by a deterministic hash of the request identity, with further partitioning when a
bucket exceeds that bound. Source declaration order does not affect filenames or emitted text.

Generated typed batches use one exact-sized array for each contiguous handler group. The
contexts and batch storage remain owned by that delivery; they are not pooled or overwritten
after a handler returns. Single-event dispatch remains a direct typed switch. Ordinary aliases
for handlers or values no longer disable referenced-event name filtering across the compilation;
event aliases are resolved once, with conservative handling of namespace and unresolved aliases.

Use `ProcessorDispatchBenchmarks`, `ReactorDispatchBenchmarks`, `HttpBindingBenchmarks`, and
`RequestDispatchBenchmarks` for the runtime paths. Source size and allocation counts are separate from timing distributions; a short
local benchmark is not a release performance guarantee.
