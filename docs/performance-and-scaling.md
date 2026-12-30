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
latency, throughput, and projection lag. Use the [worker qualification](#qualify-worker-memory) when
evaluating backlog catch-up or recovery time.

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

Handler contexts share the same immutable batch metadata within one projection transaction.
Each new transaction gets its own batch context.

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
- Ownership uses `ShardCount` shard leases (256 by default), not one lease per workload
  ([how many to use](#choose-a-shard-count)), and new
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
- When a worker gets a shard from Fitz, it starts the processors with the newest events first. It reads
  the last 64 events of each tenant to find them, and keeps watching for new ones until every processor
  in the shard has started. This only changes the order: each processor still reads from its own
  checkpoint, and the rest start in their usual turn. A worker sends at most eight of these lookups at
  a time, and skips a tenant with fewer than eight processors, where a lookup would cost about as much
  as it saves.
- Fitz's optional verified-position cache retains at most 256 routes, each at most 512 characters.
  Least-recently-used eviction and longer routes fall back to a bounded progress probe, trading a
  broker read for bounded retained route state.
- A worker shares `PortiaWorkerOptions.MaxConcurrentPasses` (64 by default) across processor passes
  and bootstrap attempts. [Dependency targets](workload-execution-design.md#dependency-admission)
  adapt below the ceiling. Woken passes get priority for up to eight consecutive admissions
  when ordinary work is eligible.
- Status RPC endpoints are registered per shard. The endpoint tracks active owners in a set,
  checks ownership before dispatch, and releases the set's backing storage when the last owner
  leaves. The worker also withdraws the shard's native endpoint.
- One commit wakes each matching processor once. Another commit during its pass starts one more pass.
- An idle workload reads its checkpoint and source and commits nothing. A projector batch with a
  matching event commits its model changes and checkpoint together. A pass that finds only unrelated
  events normally opens no write transaction. The worker keeps the scanned position and its source
  evidence for the current assignment. Fitz can filter the stream for versioned projectors too.
- One unrelated append can wake 16 projectors and cost zero projection writes. Each still reads its
  checkpoint and scans the source. A later matching batch includes the skipped progress in its commit.
  The worker also saves progress at the first batch boundary after 4,096 consecutive skips, on a
  cooperative handoff, or when a new version needs the checkpoint for activation. The handoff
  allows two seconds for admission and the write together. The projectors of a shard save one at a
  time and share ten seconds when it stops, and again for each membership change. When that is used
  up, the rest end without saving. A timeout, crash, or lost lease can
  leave uncommitted skips for the next worker to replay. [Transaction count and restart tests](../test/Portia.Tests/Workloads/WorkloadPassCheckpointTests.cs)

Every workload needs an initial pass and each pass gets a fresh dependency-injection scope. A
worker can own a workload before that pass finishes. An event awaiting the first pass stays in
the durable stream until the processor catches up. The benchmark measures ownership and readiness
separately and starts its append probes after readiness.

### Choose a shard count

Work is spread by shard count, so with few shards per worker the busiest worker gets more than its
share. Choose about 64 shards for each worker in the largest fleet you plan:

| Largest planned fleet | `FleetRunOptions.ShardCount` |
|---|---:|
| Up to 4 workers | 256 (default) |
| Up to 8 | 512 |
| Up to 16 | 1,024 |
| Up to 32 | 2,048 |
| Up to 64 | 4,096 |

Set it before the application first runs. Changing it later means stopping the whole fleet, because
workers with different values can run the same tenant at the same time. If you expect to grow, start
with the larger value: 1,024 shards cost little even on three workers.

The busiest worker's share of the average, as the median of 200 fleets with random worker IDs:

| Workers | 256 shards | 512 | 1,024 | 2,048 | 4,096 |
|---:|---:|---:|---:|---:|---:|
| 3 | 1.08 | 1.05 | 1.04 | 1.03 | 1.02 |
| 9 | 1.27 | 1.18 | 1.13 | 1.10 | 1.07 |
| 16 | 1.44 | 1.34 | 1.20 | 1.15 | 1.10 |
| 32 | 1.75 | 1.50 | 1.34 | 1.27 | 1.19 |
| 64 | 2.25 | 1.88 | 1.62 | 1.44 | 1.30 |

Tenants limit this too. A tenant never splits across workers, so 1,000 equal tenants on 16 workers go
from 1.50 to 1.31 with 1,024 shards, and more shards barely help after that. One very busy tenant stays
on one worker whatever the shard count.

The main cost is lease renewals. Each shard and each worker renews once per third of `LeaseTtl`, so at the
default 30 seconds the whole fleet makes about one request per second for every 10 shards:

| Shards | Workers | Lease renewals | All shards owned after a cold start | Join complete | Crash takeover |
|---:|---:|---:|---:|---:|---:|
| 256 | 9, 16, 32 | 26–29/s | 3–4 s | 4–5 s | 2–4 s |
| 512 | 9, 16, 32 | 52–54/s | 3–4 s | 3–6 s | 2–4 s |
| 1,024 | 9, 16, 32 | 103–106/s | 3–4 s | 3–6 s | 2–5 s |
| 2,048 | 32 | 208/s | 3–4 s | 5 s | 3–4 s |
| 4,096 | 64 | 416/s | 5 s | 4–5 s | 4 s |
| 1,024 | 3 | 103/s | 4 s | 9–10 s | 3 s |
| 4,096 | 3 | 410/s | 8 s | 24 s | 3 s |

A small fleet with many shards takes longer to finish a join, because each worker releases at most 16
shards per reconciliation. A shard that moved was without an owner for at most 1.1 seconds, except in
one 64-worker run, where the longest was 1.7 seconds.

These rows time ownership only, with empty shards, two runs each (one for 4,096 shards on 3 workers), and
workers sharing one process on an Apple silicon Mac with 18 cores. Crash takeover kills a separate worker process, whose
connection drops at once. In hosted workers with 0.5 CPU and 512 MiB each, 10,000 processors on three workers were ready
in 7.5, 8.6, and 11.3 seconds with 256, 1,024, and 4,096 shards. Only 4,096 used noticeably more memory,
about 25 MB per worker.

### Qualify a large application's installation burst

The Fitz installation fixture starts 512 HTTP route mappings and 473 processors across 40
source areas. Bootstrap commits 10,000 facts for an initial user, roles, permission assignments,
and domain baselines. The worker runs on Linux Arm64 with 0.5 CPU, 512 MiB of memory, and no swap.
Fitz runs separately.

```sh
dotnet test --project test/Portia.Fitz.Tests -c Release \
  --filter-method '*ShouldSettleInstallationGivenHundredsOfProcessorsAndRoutes'
```

The timer measures launch to the point when every checkpoint has reached the source tail. The
fixture then verifies all 118,250 committed projection rows and reactor effects. Its batch reactor
stores idempotent effects in one buffered Fitz transaction per batch before Portia advances the
checkpoint in a separate buffered transaction. A broker crash can lose recent buffered commits,
so these measurements describe acknowledged broker state during the run.

| Worker pass limit | Source emission | Catch-up from launch | Reactor effect transactions | Peak worker memory |
|---|---:|---:|---:|---:|
| Resource-derived default | 2.33 s | 18.65 s | 258 | 95.6 MiB |
| Eight | 1.79 s | 18.62 s | 842 | 88.7 MiB |
| 24 | 1.89 s | 19.12 s | 2,068 | 90.2 MiB |

Run the companion mixed-stream case to compare full replay and server-side filtering on the
same broker and worker profile. Each area receives matching and unrelated events. Both runs
verify every checkpoint at the physical tail, all 23,650 expected writes and effects, and the
absence of writes for unrelated events. The output reports emission time, launch to durable
catch-up, received event-body bytes including source proof reads, and peak worker memory.
Event-body bytes exclude protocol framing.

```sh
dotnet test --project test/Portia.Fitz.Tests -c Release \
  --filter-method '*ShouldReduceTransferredPayloadGivenMixedConstrainedInstallation' --output Detailed
```

A smaller live Fitz test replays five matching and 95 unrelated events and verifies that
filters transfer under 10% of the event-body bytes of full replay.

The command case compares direct reactor effects with commands on the same broker and worker
profile, one run after the other. One reactor in each of the 40 areas sends a command per fact
through `IRequestBus`; the other 218 keep the direct effect. Each command owns a one-event
settlement stream identified by the reaction's effect ID. The run verifies all 10,000 streams
and every checkpoint from Fitz. A separate broker test fails a checkpoint commit after its
commands commit and replays the batch.

```sh
dotnet test --project test/Portia.Fitz.Tests -c Release \
  --filter-method '*ShouldCommitEveryCommandOutcomeOnceGivenConstrainedStartupBurst' --output Detailed
```

Measured on an Apple M5 with 10 cores and 24 GB, running Docker Desktop on Linux Arm64, with
other work on the machine:

| Run and reactor effects | Emission | Launch to durable tail | Command p50 / p95 / p99 | Command commits | Reactor / projector checkpoint commits | Peak worker memory |
|---|---:|---:|---:|---:|---:|---:|
| 1, direct | 1.68 s | 20.90 s | — | 0 | 258 / 251 | 87.1 MiB |
| 1, commands | 1.14 s | 34.04 s | 2.6 / 4.0 / 4.7 ms | 10,000 | 258 / 246 | 92.7 MiB |
| 2, direct | 2.05 s | 20.17 s | — | 0 | 258 / 250 | 91.5 MiB |
| 2, commands | 1.17 s | 33.23 s | 2.6 / 4.1 / 5.2 ms | 10,000 | 258 / 250 | 88.2 MiB |

A command reactor dispatches its batch one event at a time and saves its checkpoint after the
batch, so a failed save replays up to that batch's 250 commands here.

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
these settings in `options.workerEnvironment`. The worker's pressure-triggered collection uses
the application's selected runtime configuration.

- Each of 1,000 tenants has 215 projectors and 258 reactors across 40 areas. Each cold start
  creates eight fresh containers with a 512 MiB memory limit, 0.5 CPU, no swap and no automatic
  restart. Every start must reach 473,000 active and ready workloads.
- The third fleet stays up for one hour. The coordinator appends batches of probes at one-minute
  intervals. Each probe has a unique event ID. The coordinator checks every matching processor's
  durable cursor and effect after dispatch. Projectors commit their marker with their checkpoint.
  Reactors commit a marker keyed by tenant, reactor and probe before checkpointing. Replaying the
  same event writes the same marker.
- Each worker must keep at least 10% of its memory limit free through the cold starts and ordinary
  load. The gate checks the kernel's `memory.peak` against 460.8 MiB for each worker separately.
  Missing readings or unverified limits fail qualification. The reserve is available during
  recovery. Cgroup OOM events, OOM kills, restarts and unexpected exits fail the entire run.
- Before killing the busiest worker, the coordinator commits a probe on one of its tenants. The
  seven survivors must restore all workloads. A second probe must advance that tenant's pattern.
  The coordinator tries the old reactor checkpoint and projection cursor, requires both stale
  writes to be rejected, reads back the current checkpoints, and checks all earlier effects again.
  Fresh post-recovery probes must also pass.

Each phase is flushed to `artifacts/pattern-scale/*.jsonl`. Use the per-worker current and peak
cgroup bytes for container memory, `managedHeapMegabytes` for approximate managed allocation
and `managedCommittedMegabytes` for the GC's committed memory at the last collection.
Use `gcPauseMilliseconds` to measure cumulative GC pause time, and `commitToVerifiedMs` to track how
long durable checkpoints and effects take to become visible after an append. Compare successive
`allocatedMegabytes` readings to measure allocation rates. A timeout, failed probe, missing effect, stale
write or incomplete recovery returns a nonzero exit code. A successful run ends with `complete`.
The full qualification allows 15 minutes for each startup and 130 minutes for the whole run.
`--startup`, `--limit` and `--probe` take seconds.

Run the [constrained memory fleet](../test/Portia.Tests/Fleet/ConstrainedFleetMemoryTests.cs) to
exercise three quarter-CPU workers with no swap. The test holds memory pressure in the serial
band, fills the emergency reserve, and increases the container limit in place. It checks durable
probe deadlines, lease renewals, automatic reopening, read-model values, and reactor effects.

Use the resource each operation owns when comparing memory profiles.

| Area | What bounds the working set | What to measure |
| --- | --- | --- |
| Worker | Running scopes, indexed membership, bounded notification hints, and retry state keyed by owned workload | Memory after tenant churn and retries, including scopes whose permits were returned. Backlog must make durable progress and dropped hints must be covered by a checkpoint scan. |
| Fitz and Cassie | Fitz sends bounded replay pages and shares filter clauses. Full Fitz processor batches account for serialized payload bytes. Cassie typed paging materializes the requested rows with a 200-row limit. | Replay with wide events and mixed types, and Cassie page and transaction allocations with representative row widths. The row limit makes application row width part of the memory budget. |
| Request transports | HTTP bounds generated JSON bodies and flushes streamed results incrementally. MCP bounds response size and operation time. Fitz limits requests in flight and bounds the pending queue. | Large results, slow readers, and cancellation through the normal HTTP, MCP, and RPC entry points. MCP tool handlers should bound their results before serialization. |
| Storage adapters | The AWS, Azure, and Google adapters expose object response streams. The caller owns their disposal. | Large objects with a slow or canceled consumer and steady memory across repeated reads. |
| Compiler and test hosts | Compiler caches follow Roslyn compilation lifetimes. In-memory stores retain test data for the fixture lifetime, and the in-memory Fitz RPC transport bounds unread reply frames. | Persistent compiler edits, fixture teardown, and blocked RPC writers. [Compiler qualification](compiler-benchmarks.md) |

Use `--prior-worker` with the benchmark DLL from the previous build to exercise a rolling
upgrade with two local workers against the same Fitz broker. Worker 0 runs the prior build and
worker 1 runs the current build. Run with `--victim 0` and `--victim 1` to exercise both directions.
Use 24 tenants for the smoke run. The verifier requires the selected victim to own workloads and
checks that the successor rejects a stale reactor checkpoint write.

```sh
dotnet "$bench" pattern-scale --smoke --tenants 24 --workers 2 --kill-worker \
  --prior-worker "$prior_bench" --victim 0
```

In a local qualification with .NET 11.0.1 on Linux Arm64 containers, the three cold starts took
89.7, 101.1 and 88.8 seconds. Over the starts and the 30-minute soak the highest worker peak was
363.5 MiB (29.0% headroom). After the busiest worker lost its 78,518 workloads, the seven
survivors restored readiness in 16.7 seconds. All 3,732 expected effects were present and the
two stale writes were rejected. These measurements describe one run. Placement varies with the
tenant namespace, and the same Docker Desktop broker was serving another run during startup.

### Restart Fitz under a loaded fleet

Fitz keeps leases in memory, so restarting it takes every shard from every worker. The workers get
their shards back within seconds. Every processor then starts again, and each one loads its
checkpoint and reads its source. `--restart-broker` measures both parts:

```sh
dotnet "$bench" pattern-scale --containers --workers 8 --tenants 1000 --projectors 50 --reactors 50 \
  --areas 10 --samples 40 --startup 300 --restart-broker
```

The run restarts the dedicated broker once every processor is idle. When Fitz answers again, it appends
40 events for random tenants and measures how long their processors take to handle them. It fails if a
shard stays unowned, a processor does not run again, or an event is not handled and saved.

These are three local runs of each size on December 23, 2026, with .NET 11 on Linux Arm64 containers and
`latest` Fitz. Eight workers each had half a CPU and 512 MiB. Times start when Fitz answers again, after
an outage of about 5 seconds.

| | 25,000 processors | 100,000 processors |
|---|---:|---:|
| All 256 shards owned | 5.0–5.5 s | 4.1–5.7 s |
| Every processor has run | 7.5–9.1 s | 13.2–16.1 s |
| New event reaches its first processor, median | 3.9–4.6 s | 3.8–4.0 s |
| New event reaches its first processor, slowest | 5.0–5.5 s | 4.4–5.8 s |
| Broker CPU, average (100% is one CPU) | 70–89% | 166–190% |
| Broker CPU, highest reading | 165–199% | 252–339% |

- **The reload did not overload Fitz.** It served up to 15,800 requests per second and reported no refused
  requests. Under 1% of requests waited more than 1 ms inside Fitz. It turned away 27 to 34 connection
  attempts while it was still starting, and the clients retried them.
- **New events do not wait for idle processors.** Each shard starts the processors with the newest events
  first, so an event waits about as long as its shard takes to get an owner. Before this ordering, the
  slowest events at 100,000 processors took 12.1 to 13.3 s on the same machine. Tenants with only ten
  processors gain as much: 50,000 processors in 5,000 tenants went from 10.7–13.9 s to 6.0–6.5 s.
- **Idle processors still take the whole reload.** More workers or more CPU shorten it.
- **Nothing was lost.** Every event reached every processor on its area, and its effect was saved.

### Measure Accounts requests and projection catch-up

Dispatch the standalone `Accounts performance` workflow on the candidate branch with the `accounts_baseline` commit input.
Each native Linux Arm64 job builds both revisions with the candidate's benchmark source, pulls
the latest provider images, records their digests, and starts fresh providers for every independent process run. The app
and providers have separate CPU cores. A warmup and six same-build observations precede
six paired comparisons, with the two run orders used equally.
The workflow checks the median of the six candidate-to-baseline ratios for command-append p95
and mixed-traffic commit-to-visible p99. Either metric can increase by up to 10%.
Download both `accounts-performance` artifacts, including incomplete runs if a process fails.

The workload starts the Accounts API and worker entry points. It sends demo-authenticated requests
through the HTTP pipeline and compares Fitz KV and PostgreSQL projections backed by Fitz events.
Read batches use four callers, matching the sample snapshot cache's pending-load budget for distinct
accounts. Baseline and candidate use the same width and workload.
Each row records elapsed time, individual HTTP latencies and body bytes, process-wide managed
allocation and retained bytes after collection, provider call counts, and configured read-cache
operations. Fitz counts requests from the broker metrics listener. PostgreSQL counts commands from
Npgsql activities. The conditional row counts `200` responses that serialize a balance and empty
`304` responses. The backlog row records time from an acknowledged posting through the first
verified final balance for its account. Divide the backlog posting count by catch-up elapsed time
to report throughput. This interval includes worker startup and balance probes. Mixed traffic sends
reads and postings together, then probes verified visibility after the request burst.

For a local run, provide `FITZ_TEST_ENDPOINT`, `PORTIA_ACCOUNTS_FITZ_METRICS` with the broker's
`/metrics` URL, `PORTIA_ACCOUNTS_FITZ_IMAGE` with the image name, and `PORTIA_ACCOUNTS_REVISION`.
For PostgreSQL, also set `PORTIA_ACCOUNTS_POSTGRES` to the connection string and
`PORTIA_ACCOUNTS_POSTGRES_IMAGE` to `postgres:latest`. Use `Fitz` or `Postgres` as the provider.

```sh
dotnet run -c Release --project bench/Portia.Benchmarks -- accounts Fitz artifacts/accounts-fitz.json
```

Set `PORTIA_ACCOUNTS_SMOKE=1` for a smaller workload. Compare an individual read policy on the
same build by setting `PORTIA_ACCOUNTS_SHARE_READS=0` or `PORTIA_ACCOUNTS_CONDITIONAL=0` for its
control. Preserve the same cohort and durability settings for each pair. Review same-build p95
and p99 variation against the 5% and 10% control margins before interpreting paired differences.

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
fresh scope when the processor advanced its checkpoint or the projector advanced its in-memory scan.
A non-progressing pass falls back to the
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
