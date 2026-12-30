# Workload execution design

The hosted worker owns scheduling, notification and status lifetimes, and readiness for each
coordinator ownership callback. `WorkloadPass` binds the workload and runs scoped work through its
registered descriptor. `WorkloadPassTransition` runs one pass, then reports whether to continue, wait
for the source, delay, or stop. The hosted worker owns the
waits, deadlines, notifications, and coordinator callback.

## Ownership and execution

The coordinator grants one ownership callback for a workload identity and signals revocation through
its cancellation token. Each callback owns its bound event-stream pattern, retry state,
notifications, and status registration. Bind the same concrete pattern in each
fresh pass scope and reject a different pattern before invoking handlers. A broker lease controls
placement. The checkpoint comparison fences durable writes.

The admission gate limits concurrent work in one worker. Each admitted pass creates one scope and
disposes it before returning the permit, including when a handler or cleanup fails. The pass tells
the worker to continue, wait for events, defer admission, or handle a failure. Idle waits, retry
delays between passes, and optional transport setup are outside the admission budget. Event wakeups
and immediate continuations use the gate's priority lane. When peers are queued, a pass that has
used its time slice yields after a confirmed batch and rejoins the ordinary lane. An in-progress
batch keeps its transaction, checkpoint and exact replay bounds.

A pass that waits for a dependency gives its dispatch slot back. Its shard offers one waiting pass for
each set of dependencies, parks other work that needs the same set, and keeps starting work that does
not. A retry that is due takes a turn at least every eighth dispatch, so a long scan cannot hold it
back. Workloads removed from a shard end in turn in the background. A stuck cleanup delays the next one
by up to two seconds and does not stop the rest of the shard. A workload assigned back starts again after
its own cleanup has finished.

## Dependency admission

Each worker reserves a worker slot and all required dependency slots together. The worker
ceiling is derived from host resources up to 64, unless explicitly configured. Each dependency
starts at four or the lower ceiling. A queued pass
can be bypassed when any required resource is full. A matching wakeup can promote an initial
poll. After eight priority admissions the next eligible ordinary waiter goes first.

Cassie connection exhaustion and confirmed schema serialization rollbacks, and Fitz stream
or KV busy responses, signal pressure. An explicit busy or full response during a reaction
affects the declared Fitz send dependency only. The worker halves that dependency's target, rounding
down to at least one, once per in-flight generation. Active work drains. Successful saturated
work with queued demand can add one slot per second after a two-second cooldown. Retry budgets
still apply. Cancellation, handler failures, unknown commits and generic timeouts cannot
independently trigger reductions.

A provider-declared connection-pool size caps its matching local dependency budget, including
recovery. Cassie's `MaxPoolSize` therefore bounds concurrent projection
passes on each worker, including projector passes that gave their slot back. Applications must still budget the aggregate connections across replicas
against the shared server's capacity. Workers adapt independently and reserve no global quota.

Reactor checkpoint saves and schedule firings share the worker's `operations` budget. Projector
passes use `projections`.

Application-owned dependencies can declare their own local ceiling and provider-specific pressure
signal. Add the same name to `WorkloadOptions.Dependencies` and register the limit with the host:

```csharp
services.AddSingleton(new WorkerDependencyCapacity(
    "catalog.pool",
    maximumConcurrency: 2,
    isCapacityFailure: error => error is CatalogPoolFullException,
    duringHandling: true));
```

The ceiling applies to each worker, and pressure halves only the matching dependency's budget.
`duringHandling` enables the signal for exceptions reported while a handler is running. Classify
only explicit pool-full or capacity refusals; ordinary business errors should not reduce admission.
The aggregate resource budget still needs to account for every replica.

When the worker observes memory pressure, it can request an aggressive compacting collection and
resample headroom before reducing admission. Collection cooldown is shared across the process. It
starts at 30 seconds and grows to five minutes for slow, failed, or ineffective attempts.

At 5% headroom or less, the worker admits one pass at a time and caps a fresh pass at 32 events.
The next eligible pass can start when the current scope finishes. Existing scopes keep counting
after they give back admission capacity, including during separate schema preparation. Passes
yield at a batch boundary. Above 10% headroom, normal targets recover gradually.

At the emergency reserve, the lower of 2% of the measured limit and 8 MiB, new passes wait. Two
trusted readings above twice the reserve reopen serial admission. Missing readings keep the stop
in place and produce warnings. Lease renewal has its own lifetime and holds no pass permit.

The automatic ceiling uses the processor quota and the configured maximum. Headroom constrains the
current target and its startup fan-out, so a worker can take advantage of a live memory-limit increase.

Cassie releases the ordinary processing connection and admission slots before waiting for
the database's single schema lane. It opens a separate connection, checks the claim and
retained history again and commits DDL with its fenced preparation receipt. Processing
reacquires its permits before continuing. Prepared versions skip this lane.

Inspect `Execution.Admission` locally or via Fitz for target, maximum, in-flight and waiting
counts, and adjustment time and reason.
Readiness also reports `worker_admission_retained`, the scopes and granted passes still consuming
memory, including work that returned its logical permit.
The meter records `portia.admission.decision` with `portia.reason` values `reduction`, `recovery`,
and `saturation`, plus queue time by dependency and gauges for the current target,
maximum and memory pause. [Instruments](observability.md#instruments)
[Connection budgeting](application-setup.md#budget-connections)

## Durable progress

Each admitted pass opens a fresh scope, loads the stored checkpoint, and reads the next events. An
idle workload stops there and commits nothing. A pass with events runs each batch and commits once.
Fitz bounds each replay request by count and bytes. Full replay also bounds a materialized handler
batch to 1 MiB of encoded event bodies. A supported event that exceeds a limit can advance by itself.

A projector commits its read-model updates with its checkpoint. A reactor saves its checkpoint after
the batch's effects succeed. The save compares the stored checkpoint with the one the pass loaded,
so a revoked worker cannot move it. If a commit's outcome is unknown, the retry reloads the
checkpoint before it runs a handler. When a scope fails to dispose after a confirmed commit,
preserve the committed progress and record cleanup separately. An expected business rejection is a
domain outcome, and cross-aggregate assumptions still require the participants' authoritative
outcomes. See [validation authority](validation-authority.md) and [operations](operations.md).

## Notifications and shutdown

Subscribe independently of handler execution. Pending or failed subscription setup leaves polling
available and does not hold a pass permit or spend the processor's retry budget. A workload observes
an attached subscription before a fresh checkpointed pass, then waits on it after catching up. This
orders the catch-up after attachment and covers events committed during setup. Wakeups, reconnect
gaps, and the periodic backstop schedule reads of durable state. Processor status registration has a
separate retry loop and can remain unavailable while the workload makes progress.

When the worker observes revocation, stop admitting passes and cancel the optional transport work.
Join pending attachment, record attachment errors during revocation as cleanup, and dispose a
subscription that completes during the join. Return from the ownership callback after acquired
resources are disposed. A provider that ignores cancellation can delay that join. The coordinator's
existing shutdown policy still applies, and in-flight writes remain subject to durable fencing.
Preserve the original processing failure when cleanup also fails.

The Fitz fleet keeps the lease scope open while a revoked partition stops. A grant that arrives
during revocation is released without starting work. Owned partitions keep renewing through
cleanup until it completes or reaches `PartitionStopTimeout`. An actual loss of ownership cancels
work immediately, and that work has the same limit to stop. A worker that is shutting down gives up
its membership before it waits for its partitions, so peers do not wait for its slowest one. A worker
that lost its membership can rejoin while earlier partitions stop, and starts none of those again
until they have.

The `portia.workload.ready` metric records the first successful catch-up after the configured
notification transport has attached, or after the first catch-up in polling mode. The metric
remains recorded for the ownership callback. The [replica readiness probe](application-setup.md#worker-fleet-readiness)
reports local admission conditions. The checkpoint governs durable progress.

## Acceptance checks

| Boundary | Required result | Tests |
| --- | --- | --- |
| Notification attachment and revocation | A pending attach leaves the pass permit available. Shutdown joins and disposes a late subscription without starting a new pass after observing cancellation. | [Workload lifecycle](../test/Portia.Tests/Workloads/WorkloadLifecycleTests.cs) |
| Admission and catch-up | The worker stays within its pass limit. Readiness follows catch-up, and a healthy idle subscription uses its backstop. | [Pass admission](../test/Portia.Tests/Workloads/WorkloadPassAdmissionTests.cs) and [backstop](../test/Portia.Tests/Workloads/WorkloadBackstopTests.cs) |
| Retry and wakeup retention | With all 512 workloads retrying, 512 independent attempt counts survive with zero admission waiters or permits held by retries. A 256-entry wakeup queue defers overflow and admits an eligible cold pass after eight priority passes. | [Pass transitions](../test/Portia.Tests/Workloads/WorkloadPassTransitionTests.cs) |
| Pass inputs and cleanup | A new scope cannot change the stream pattern. An already loaded checkpoint is used for that pass. A disposal error preserves the primary processing failure. | [Workload lifecycle](../test/Portia.Tests/Workloads/WorkloadLifecycleTests.cs) and [pass checkpoints](../test/Portia.Tests/Workloads/WorkloadPassCheckpointTests.cs) |
| Retry and suspension | A retry uses a fresh scope and the stored checkpoint. A permanently failed workload stays suspended through wakeups and rescans until it is assigned again, while its peers continue. Revocation stops further retries. | [Workload recovery](../test/Portia.Tests/Workloads/WorkloadRecoveryTests.cs) and [shard dispatch](../test/Portia.Tests/Workloads/ShardDispatchTests.cs) |
| Durable completion | An idle pass commits nothing and a batch commits once. A lost reply or failed cleanup after a commit does not reapply the batch. A late writer is rejected after its successor advances. | [Projection recovery](../test/Portia.Tests/Projections/ProjectionRecoveryTests.cs) and [reactor runner](../test/Portia.Tests/Reactions/ReactorRunnerTests.cs) |
| Failure and status | Permanent failures stop replay, transient failures retry within budget, and status registration failures leave processing available. | [Retry audit](../test/Portia.Tests/Workloads/RetryAuditTests.cs) and [status hosting](../test/Portia.Tests/Workloads/ProcessorStatusHostingTests.cs) |

From the repository root, run these focused checks before extracting another part of the loop. The
command should report a passing run with zero skipped tests. Use the [contributing guide](../CONTRIBUTING.md)
to run the broker, Cassie, and crash integration tests for cross-process leases and checkpoint fencing.

```sh
dotnet test --project test/Portia.Tests/Portia.Tests.csproj -c Release \
  --filter-class '*WorkloadLifecycleTests' --filter-class '*WorkloadPassAdmissionTests' \
  --filter-class '*WorkloadPassCheckpointTests' --filter-class '*WorkloadRecoveryTests' \
  --filter-class '*WorkloadBackstopTests' --filter-class '*ProcessorStatusHostingTests' \
  --filter-class '*PassGateTests' --filter-class '*ProjectionRecoveryTests' \
  --filter-class '*ReactorRunnerTests' --filter-class '*ValidationAuthorityTests' \
  --filter-class '*RetryAuditTests'
```

## Bounded shard scheduling

Freeze new admission and pressure heuristics while this design is qualified. Correctness fixes and
maintained resource limits continue to apply to the shipping worker.

Prototype a bounded ready queue for each owned shard, with a shared worker concurrency budget.
Keep tenant-affine shard leases and each processor's logical workload identity. Enumerate tenant
and processor keys lazily. A fresh pass scope binds the same pattern, establishes durable
authority, processes a bounded batch, and releases its resources. A key with remaining work
rejoins behind the other eligible keys. Wakeups can promote due work within a bounded burst.
A sweep uses membership, processor registrations, and authoritative checkpoints to recover after
reconnect or overflow.

Fitz supplies the driver with a membership snapshot function scoped to each owned shard. A
snapshot indexes tenants and shares the registration names. It constructs a tenant workload
identity when the driver enumerates it. A retry reports its next due time.

Eligible passes from the same shard can use multiple worker slots. A shard queues at most one
additional pass while the shared dispatch budget is full. Tenant removal cancels the active pass
for the removed key. The driver keeps that key assigned until the pass and its cleanup finish,
so a tenant that reappears cannot begin another pass on the same key during cleanup.

Live tasks and scopes grow with owned shards and active pass slots. Tenant membership and
processor descriptors remain indexed. Retain sparse progress and retry state for unfinished keys.
A design that frees a slot by dropping the failure attempt counter changes retry behavior.
Deduplicate pending wakeups per admitted key and set one rescan flag when a shard's ready set
fills. Measure the separate memory cost of delayed retry records, terminal outcomes, wakeup
keys, and checkpoint caches with every workload failing or waiting. If that retained state
exhausts the worker budget, qualify a lossless bounded representation before using the candidate.

One runner per processor and shard would create up to 121,088 logical lanes at 256 shards and
473 processors. The shared scheduler lets busy and idle processors use the same finite set of
slots. Keep the current scheduler as the comparison baseline. Worker limits, provider pool
ceilings, scope cleanup, and revocation fences apply in both designs.

### Measured comparison

| Evidence | Resource profile | Result |
| --- | --- | --- |
| Reviewed current worker in [PR #562](https://github.com/cntryl/portia/pull/562) | Eight Linux Arm64 containers, each at 0.5 CPU and 512 MiB with no swap, 1,000 tenants and 473 processors | Three cold starts reached 473,000 ready workloads in 89.7, 101.1 and 88.8 seconds. The 30-minute soak peaked at 363.5 MiB. The seven survivors recovered in 16.7 seconds after the busiest worker lost its 78,518 workloads. The gate verified 3,732 committed effects and both stale-write refusals. |
| Older constrained deployment in [#541](https://github.com/cntryl/portia/issues/541) | Three, six, and nine workers at 0.5 CPU and a reported 512 MB limit, with several hundred global workloads | No observed deployment completed its first bootstrap in about 15 minutes. This used an older build and a different workload from the scale qualification. |
| Current constrained regressions | [Constrained fleet tests](../test/Portia.Tests/Fleet/ConstrainedFleetIntegrationTests.cs) and [startup and recovery fixes](https://github.com/cntryl/portia/pull/564) | Constrained fleet cases passed at three, six, and nine workers in PR #562. Comparable elapsed times were not published. |
| Bounded shard prototype | Repeat the scale and constrained profiles | Startup, soak, takeover, and memory improvements require measurements on both implementations with equivalent inputs. |

Run both implementations with the same broker, SDK and container images, cgroup settings,
worker count, workload definitions, and probe schedule. Record startup and recovery times,
per-worker kernel memory peaks, and the committed effects and cursors. Use the existing 10%
ordinary-load memory reserve. An unexpected restart, OOM, or missing probe fails the gate.
Compare constrained cold starts separately from the large pattern gate.
[Pattern scale qualification](performance-and-scaling.md#qualify-worker-memory)

### Release gates

| Boundary | Required observation |
| --- | --- |
| Fairness under skew | A repeatedly woken key cannot keep passing a key eligible for the same resource. In a deterministic clock test, measure admissions from the first pass slot with capacity for the cold key's required dependencies. Admit it within one ordinary scan plus the bounded priority burst, including after wakeup overflow. Include global work and tenant additions, and measure tail wait under skew in both qualification profiles. |
| Failure isolation | One tenant's transient retries return the permit and retain the next due time. Permanent failure settles that workload's status. Verify another tenant progresses before the failed workload's next retry. Exercise a newer-schema wait when that policy lands, retaining its checkpoint and keeping peer progress observable. |
| Fenced handoff and replay | Suspend a pass after it reads progress, revoke its shard, then let a successor advance the checkpoint. Reject a late old model write or reactor checkpoint. Repeat with both old-to-new and new-to-old handoffs. If a pass committed before losing its reply, the successor reconciles the recorded progress before running handlers. Drop and duplicate wakeups during handoff and verify checkpoint, projection rows, and replay-safe effects. |
| Logical visibility | Replica readiness and processor status report catch-up, retry, blocked execution, and ownership for the same logical workload. An idle key and a failed key remain distinguishable outside a live pass. Exercise operator inspection after owner movement. |
| Bounded work | Saturate the runnable set and provider pool, then release capacity. Scope counts remain at the admitted limit. Polling recovers coalesced signals, and the constrained fleet continues bootstrapping and making durable progress. |

First extract and exercise one scheduling transition with the existing `WorkloadPass`.
Next replace per-workload callback loops with bounded dispatch under the existing shard leases
and add mixed-host parity and failure qualification. Finally remove admission machinery made
unnecessary by the measured design. Keep resource limits in effect through the rollout.
[Pass transition](https://github.com/cntryl/portia/issues/609) ·
[Shard dispatch](https://github.com/cntryl/portia/issues/610) ·
[Admission cleanup](https://github.com/cntryl/portia/issues/611)

Third-party implementations of `IWorkloadCoordinator` migrate from a lifetime callback per workload
to owned partitions and bounded pass dispatch. Keep worker and provider ceilings and the current
component and bootstrap identities. Retire pressure-only callbacks on `WorkerDependencyCapacity` if
tests show fixed ceilings and explicit provider refusal handling cover the same limits. Publish the
exact API and diagnostic changes with the migration, including Accounts and smoke consumers.

Keep checkpoint names, canonical stream patterns, rebuild generations, and shard placement.
Reconstruct scheduling state from existing authority. Old and new hosts may own different shards
during rollout, with the same lease revocation and durable write fences. Test a successor from
either build resuming a checkpoint created by the other.
