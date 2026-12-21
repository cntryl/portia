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
  `MultiTenantRunnerOptions.MaximumConcurrentStarts` (effective cgroup processor count,
  capped at eight, by default).
  It releases a slot when a callback returns its workload task, so tenant scopes and synchronous
  workload setup arrive in a bounded burst without tying up a slot for each workload's lifetime.
  This long-lived callback API keeps one runner task and cancellation source per tenant. Portia's
  workload service uses one membership observer to update tenant identity groups. Both paths retry
  transient cursor creation and watch failures after the configured restart interval.
- The single-process coordinator reuses its hash-based workload membership set while an immutable
  snapshot instance remains unchanged. It rebuilds the set when membership changes, so ordinary
  reconciliation does not allocate one full-size membership set every second.
- Single-process workload callbacks use bounded synchronous startup admission. Its default is
  processor count capped at eight; configure `UseSingleProcessWorkloads(maximumConcurrentStarts: ...)`
  for a smaller or larger burst. Pending starts keep only their identities until a slot opens.
  Reconciliation continues while startup slots are busy so removed workloads leave the queue.
- A membership snapshot holds one group per active tenant and a shared set of processor names.
  Fitz assigns each tenant to a shard before creating workload identities. Only owned shards need
  those objects, and releasing a shard drops its bucket. A local coordinator that needs all the
  identities creates each tenant's array on first enumeration and reuses it across membership changes.
- Dispatch lookup stores registrations once and tracks active tenants once, so its additional entries
  scale with registrations plus tenants instead of duplicating one lookup entry per tenant workload.
- Ownership uses `ShardCount` shard leases (256 by default), not one lease per workload, and new
  shard acquisitions are spread over reconciliations (`MaxAcquisitionsPerReconciliation`). Each
  worker keeps at most four acquisition requests in flight, leaving capacity for lease renewals.
- A membership change refreshes active shard buckets in one scan of the snapshot. If a revoked
  workload reappears, it waits for its prior callback to exit while other workloads on the
  shard can start.
- Each worker limits concurrent workload starts across its shards to its available processor count.
  A start returns its slot as soon as the workload enters asynchronous execution, keeping large
  ownership changes from queueing every workload callback ahead of lease renewal work.
- When a shard supervisor observes 256 queued passes, it leaves further starts in the shard
  bucket. It checks again within 100 ms while continuing to process removals and failures.
  Concurrent starts and existing workloads can still enqueue passes, so 256 is a threshold
  for deferring starts. The worker's pass limit governs actual execution.
- Each worker holds one event subscription per owned tenant realm. Readers of the same pattern
  share the wait for a broker signal. A canceled reader leaves the others subscribed.
  A subscribed workload runs when woken, after a reconnect or overflow gap, or on its jittered
  `BackstopInterval` sweep (10 minutes by default). `PollInterval` applies only without a subscription.
- Fitz's optional verified-position cache retains at most 256 routes, each at most 512 characters.
  Least-recently-used eviction and longer routes fall back to a bounded progress probe, trading a
  broker read for bounded retained route state.
- A worker shares `PortiaWorkerOptions.MaxConcurrentPasses` (64 by default) across processor passes,
  journal acquisition, and bootstrap attempts. [Dependency targets](workload-execution-design.md#dependency-admission)
  adapt below the ceiling. Woken passes get priority for up to eight consecutive admissions
  when ordinary work is eligible.
- Status RPC endpoints are registered per shard. The endpoint tracks active owners in a set,
  checks ownership before dispatch, and releases the set's backing storage when the last owner
  leaves. The worker also withdraws the shard's native endpoint.
- With the operational journal, an idle healthy workload does not acquire its journal document;
  it acquires before its first batch, or at once when the journal records failures, a block, an
  interrupted attempt or a repair.

Every workload needs an initial pass and each pass gets a fresh dependency-injection scope. A
worker can own a workload before that pass finishes. An event awaiting the first pass stays in
the durable stream until the processor catches up. The benchmark measures ownership and readiness
separately and starts its append probes after readiness.

### Qualify a large application's installation burst

The Fitz installation qualification starts the worker with 512 Portia HTTP mappings and
473 distinct processors across 40 source areas. Its bootstrap commits 10,000 facts for an
initial user, roles, permission assignments, and domain baselines. One worker handles the
single installation tenant with 0.5 CPU, 512 MiB of memory, and no swap.

```sh
dotnet test --project test/Portia.Fitz.Tests -c Release \
  --filter-method '*ShouldSettleInstallationGivenHundredsOfProcessorsAndRoutes'
```

The test verifies all 473 checkpoints and 118,250 committed projection rows and reactor
effects against Fitz. It reports source emission time, time from fresh worker launch to
checkpoint catch-up, and peak cgroup memory. It exercises route registration with a shared
request contract. The broker runs separately from the worker budget. See the setup below
for the dedicated broker and worker image settings.

The catch-up timer stops when the verifier observes every checkpoint at its source tail.
It then checks every projection row and reactor effect in committed broker state. The
pinned Linux Arm64 runs use one event type per source and exercise matching work.

The current fixture writes a reactor batch in one buffered effect transaction, then saves one
buffered checkpoint. Projection writes and their checkpoint commit in the same transaction.
Fitz can lose recent buffered commits on a broker crash. This qualification checks committed
state on a running broker. [Fitz KV commit persistence](https://github.com/cntryl/fitz/blob/main/docs/clients/spec/kv.md#commit-persistence)

| Worker pass limit | Source events committed | Catch-up from worker launch | Reactor effect transactions | Peak worker memory |
|---|---:|---:|---:|---:|
| Resource-derived default | 2.15 s | 18.15 s | 258 | 93.7 MiB |
| Explicit eight passes | 2.56 s | 16.70 s | 646 | 91.3 MiB |
| Explicit 24 passes | 3.12 s | 19.63 s | 1,929 | 97.4 MiB |

Earlier runs used a synchronous transaction per reactor effect.

| Worker pass limit and reactor checkpoint policy | Source events committed | Catch-up from worker launch | Peak worker memory |
|---|---:|---:|---:|
| Resource-derived default, per event | 11.67 s | 299.39 s | 113.7 MiB |
| Explicit eight passes, per event | 2.74 s | 103.19 s | 101.2 MiB |
| Resource-derived default, bounded batches | 4.85 s | 82.12 s | 103.4 MiB |
| Explicit eight passes, bounded batches | 2.17 s | 42.17 s | 99.5 MiB |
| Explicit eight passes, bounded batches after filter integration | 2.75 s | 46.43 s | 100.2 MiB |
| Explicit 24 passes, bounded batches after filter integration | 2.87 s | 106.86 s | 106.3 MiB |

The installation fixture routes one event type per source, so it measures catch-up without sparse
filter savings. `FitzBrokerIntegrationTests.ShouldReduceTransferredPayloadGivenSparseMixedEventHistory`
compares an unfiltered read and an automatically filtered reactor read over the same 100-event Fitz
stream. Five events match the reactor and 95 unrelated events carry larger payloads. The test verifies
all five matches, the tail checkpoint, and filtered event-body transfer below 10% of full replay.
This measurement counts event bodies delivered to the Portia stream client, excluding protocol
framing and broker-side work.

These three runs used the Portia runtime at PR revision `8ac2a533`; the test harness allows a
longer Fitz readiness window for a cold local broker. Every run verified all 473 checkpoints and
118,250 writes and effects, with zero reported processor exceptions, lease losses, or worker
restarts. The explicit pass limits are qualification cases. This proves the current constrained
installation fixture; it does not replace the separate matched 473,000-workload fleet
qualification.

### Qualify worker memory

Build the Release benchmark from the repository root. The short run exercises Docker, probe
verification and recovery. The full run uses the same paths at the merge gate's scale.

```sh
dotnet build bench/Portia.Benchmarks -c Release
bench=bench/Portia.Benchmarks/bin/Release/net11.0/Portia.Benchmarks.dll
dotnet "$bench" pattern-scale --smoke --containers --workers 2 --kill-worker
dotnet "$bench" pattern-scale --qualify --probe 30
```

The coordinator starts a dedicated Compose broker on loopback ports 40902 and 40903. Use Docker
with cgroup v2 and enough capacity for eight workers plus Fitz. Reproduce CI with
`FITZ_TEST_IMAGE=ghcr.io/cntryl/fitz:latest` and `PORTIA_SCALE_WORKER_IMAGE` from the
[qualification workflow](../.github/workflows/pattern-scale.yml). Workers mount the build output read-only.
Keep that directory unchanged during the run. Stop the broker afterward with
`docker compose -p portia-pattern-scale -f bench/fitz-performance.compose.yaml down`.

The 512 MiB worker containers set `DOTNET_GCConserveMemory=9` and
`DOTNET_GCHighMemPercent=0x46` (70%). These [.NET GC settings](https://learn.microsoft.com/en-us/dotnet/core/runtime-config/garbage-collector)
favor compaction at lower memory pressure and can increase pause times. The launcher also sets
[`MALLOC_ARENA_MAX=2`](https://sourceware.org/glibc/manual/latest/html_node/Memory-Allocation-Tunables.html)
to limit the number of glibc allocation arenas on machines with many visible CPUs. The run records
these settings in `options.workerEnvironment`. They apply only to the benchmark worker containers.
Portia leaves application GC and allocator policies unchanged.

- Each of 1,000 tenants has 215 projectors and 258 reactors across 40 areas. Each cold start
  creates eight fresh containers with a 512 MiB memory limit, 0.5 CPU, no swap and no automatic
  restart. Every start must reach 473,000 active and ready workloads.
- The third fleet stays up for 30 minutes. The coordinator appends batches of probes at one-minute
  intervals. Each probe has a unique event ID. The coordinator checks every matching processor's
  durable cursor and effect after dispatch. Projectors commit their marker with their checkpoint.
  Reactors commit a marker keyed by tenant, reactor and probe before checkpointing. Replaying the
  same event writes the same marker.
- Each worker must keep at least 10% of its memory limit free through the cold starts and ordinary
  load. The gate checks the kernel's `memory.peak` against 460.8 MiB for each worker separately.
  Missing readings or unverified limits fail qualification. The reserve is available during
  recovery. OOM kills, restarts and unexpected exits fail the entire run.
- Before killing the busiest worker, the coordinator commits a probe on one of its tenants. The
  seven survivors must restore all workloads. A second probe must advance that tenant's pattern.
  The coordinator tries the old reactor checkpoint and projection cursor, requires both stale
  writes to be rejected, reads back the current checkpoints, and checks all earlier effects again.
  Fresh post-recovery probes must also pass.

Each phase is flushed to `artifacts/pattern-scale/*.jsonl`. Use the per-worker current and peak
cgroup bytes for container memory, `managedHeapMegabytes` for approximate managed allocation
and `managedCommittedMegabytes` for the GC's committed memory at the last collection.
Compare successive `allocatedMegabytes` readings to measure allocation rates. A timeout, failed probe, missing effect, stale
write or incomplete recovery returns a nonzero exit code. A successful run ends with `complete`.
The full qualification allows 15 minutes for each startup and 100 minutes for the whole run.
`--startup`, `--limit` and `--probe` take seconds. The qualification has no throughput target.

Use `--prior-worker` with the benchmark DLL from the previous build to exercise a rolling
upgrade with two local workers against the same Fitz broker. Worker 0 runs the prior build and
worker 1 runs the current build. Run with `--victim 0` and `--victim 1` to exercise both directions.
Use 24 tenants for the smoke run. The verifier requires the selected victim to own workloads. With `--operations`, the
verifier reads the successor's operational reactor checkpoint and attempts a stale journal write
using the prior session. The regular run checks stale standalone reactor checkpoint writes.

```sh
dotnet "$bench" pattern-scale --smoke --tenants 24 --workers 2 --kill-worker \
  --prior-worker "$prior_bench" --victim 0
```

A matched Linux Arm64 run compared the callback scheduler at `49ce42f0` with bounded
shard dispatch at `f059dfc4`. Both used the same corrected verifier, Fitz image
`sha256:c3dd5bc8e124e63273f6e988066b3d863cc166fb1bc8578e7df0a958820ab30d`, and
.NET 11.0.1 runtime image
`sha256:5cc5fe85eb117efd296c76547c44d24ff2aea1e90000a881f0a1c15748efda60`.
The two runs used eight workers with 0.5 CPU, 512 MiB and no swap per worker, a ten-second
shard lease, and a 30-minute soak. Startup advanced all 473,000 workloads to ready in each
round. The matched profile used standalone checkpoints.

| Measurement | Callback scheduler | Bounded shard dispatch |
|---|---:|---:|
| Cold start to ready, three rounds | 74.4 s, 71.4 s, 71.9 s | 56.2 s, 62.3 s, 67.3 s |
| Highest worker peak across cold starts | 313 MiB | 211 MiB |
| Highest worker peak during the soak | 363 MiB | 255 MiB |
| Lost shard owner's active workloads | 77,572 | 65,274 |
| Readiness restored after owner loss | 15.6 s | 12.7 s |
| Highest worker peak during takeover | 363 MiB | 262 MiB |
| Total elapsed | 2,082.7 s | 2,087.0 s |

Each run verified all 3,732 expected durable effects after recovery with no duplicate handling
observed. Stale projector and reactor checkpoint writes were rejected. No worker hit its
memory limit. Shard placement differed between the two runs, so the reported peak and takeover
measurements include that variation. Mixed-host smoke separately exercises operational journal
fencing in both takeover directions.

The integrated candidate at `9c1d69b6` also completed one local cold start and takeover run with
the same 1,000-tenant, 473-processor shape and worker limits. Eight Linux Arm64 workers reached
all 473,000 ready workloads in 58.6 s. After the worker owning 74,734 workloads was killed, the
survivors restored readiness in 11.4 s. The highest worker peak, including takeover, was 238 MiB.
Before and after takeover, probes verified effects with no duplicate handling; stale projector
and reactor checkpoint writes were rejected. The run used the same Fitz and .NET runtime image
digests listed above. It ran on a macOS 27.3 Docker host, with no 30-minute soak, so it is current
startup and recovery evidence rather than a matched Linux qualification.

The same bounded-dispatch build also passed the constrained fleet qualification with
three, six, and nine workers. Each worker had 0.5 CPU, 512 MiB of memory, and no swap.
The test used the same Fitz and runtime images and Cassie image
`sha256:cfcaa5e8e85144a0e92653a544c302064197a9cd08715ea31fe2938d3bae2a50`.
It exercised cold startup, dependency recovery under memory pressure, lease renewal under
sustained CPU load, owner loss, and worker restart. Each profile recovered all 256 shards,
rejected a stale reactor journal write, verified every expected effect and projected value,
and reached the original workload placement after restart.

| Workers | Initial shard coverage | Recovery after owner loss | Elapsed to original placement | Highest pressure sample | Skipped / completed firings |
|---:|---:|---:|---:|---:|---:|
| 3 | 14.2 s | 17.5 s | 6 min 46.4 s | 450 MiB | 1 / 5 |
| 6 | 10.7 s | 15.8 s | 6 min 39.1 s | 472 MiB | 1 / 5 |
| 9 | 9.8 s | 17.8 s | 6 min 42.1 s | 453 MiB | 2 / 4 |

### Queue delivery and tenant membership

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
| `IWorkloadPartitionCoordinator` | Fitz fleet coordination | `WorkloadCoordinatorConformance` | Run distributed conformance before scaling a custom coordinator beyond one replica |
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
