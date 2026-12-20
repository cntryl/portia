# Workload execution design

The hosted worker owns scheduling, notification and status lifetimes, and readiness for each
coordinator ownership callback. `WorkloadPass` binds the workload and runs scoped work through its
registered descriptor. `WorkloadPassTransition` runs one pass or establishes a needed journal owner,
then reports whether to continue, wait for the source, delay, or stop. The hosted worker owns the
waits, deadlines, notifications, and coordinator callback.

## Ownership and execution

The coordinator grants one ownership callback for a workload identity and signals revocation through
its cancellation token. Each callback owns its bound event-stream pattern, retry state, optional
operational session, notifications, and status registration. Bind the same concrete pattern in each
fresh pass scope and reject a different pattern before invoking handlers. A broker lease controls
placement. The native checkpoint comparison and the operational owner check fence durable writes.

The admission gate limits concurrent work in one worker. Each admitted pass creates one scope and
disposes it before returning the permit, including when a handler or cleanup fails. The pass tells
the worker to continue, wait for events, defer for retry or repair, acquire the journal, or handle
a failure. Idle waits, retry delays between passes, and optional transport setup are outside the
admission budget. Event wakeups and immediate continuations use the gate's priority lane. When
peers are queued, a pass that has used its time slice yields after a confirmed batch and rejoins
the ordinary lane. An in-progress batch keeps its transaction, checkpoint and exact replay bounds.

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
recovery and fleet-hint alignment. Cassie's `MaxPoolSize` therefore bounds concurrent projection
passes on each worker. Applications must still budget the aggregate connections across replicas
against the shared server's capacity; fleet hints are advisory and do not reserve a global quota.

Fitz operational block notifications share the worker's operations budget. A worker's startup
concurrency ceiling also caps how many notification targets it starts, up to the dispatcher's
32-target maximum. The dispatcher pages through its target index according to available callback slots.
Each read holds an admission permit and retries from the same cursor after a failure. Active callbacks
hold a permit until their leased delivery settles.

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

At critical memory pressure, the worker stops admitting new passes and lets held permits drain.
Critical pause uses measured container headroom, independent of a sampler's pressure flag. It enters
below 5% and recovers above 10%, then restarts with a one-permit ramp. Worker status reports the
current target and pause reason. A permit covers the work through scope cleanup.
Unless `MaxConcurrentPasses` is configured, automatic admission also applies the container's
cgroup CPU quota, CPU throttling, and memory headroom to the worker ceiling.
The effective quota also bounds tenant, single-process, and Fitz sharded startup fan-out.

Cassie releases the ordinary processing connection and admission slots before waiting for
the database's single schema lane. It opens a separate connection, checks the claim and
retained history again and commits DDL with its fenced preparation receipt. Processing
reacquires its permits before continuing. Prepared versions skip this lane.

Inspect `Execution.Admission` locally or via Fitz for target, maximum, in-flight and waiting
counts, adjustment time and reason, fleet starting value, peer observation time and fallback.
The meter records `portia.admission.decision` with `portia.reason` values `reduction`, `recovery`,
`saturation` and `hint_failure`, plus `portia.admission.queue.duration` in seconds.
[Connection budgeting](application-setup.md#budget-connections)

## Durable progress

A healthy idle workload can inspect its native checkpoint and journal without acquiring journal
ownership. When a probe finds events or pending recovery, the worker retains the bound journal
target after the probe scope and permit have been released. Each ownership acquisition attempt
uses the gate's ordinary lane for the journal read and compare-and-exchange. The session reports
`waiting_for_journal` and backs off with the permit returned. A retry that finds its own owner ID
adopts the persisted row and keeps the recovery sources captured before the write. An attempt
checks for revocation when admitted and again after reading the row.

Once ownership is confirmed, the worker admits a fresh pass with the original wake priority. Its
new scope reloads the authoritative native checkpoint, reconciles journal progress, checks any
repair approval, persists the required attempt start, and runs the handler and receipt handling.
Required journal failures keep that workload from advancing until authority is established.

A projector commits its read-model updates with its native checkpoint. An operational reactor
commits its checkpoint and completion receipt together. The journal may record diagnostic and repair
state for a projector, while the projector's native checkpoint determines what it has processed.
If a receipt is uncertain, retain that state until reconciliation establishes what committed. When a
scope fails to dispose after a confirmed commit, preserve the committed progress and record cleanup
separately. An expected business rejection is a domain outcome, and cross-aggregate assumptions still
require the participants' authoritative outcomes. See [validation authority](validation-authority.md)
and [operations](operations.md).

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
work immediately. Worker shutdown also gives the membership lease the same bounded drain period,
so it can stay renewable while partitions stop and the membership observer closes.

The `portia.workload.ready` metric records the first successful catch-up after the configured
notification transport has attached, or after the first catch-up in polling mode. The metric
remains recorded for the ownership callback. The [replica readiness probe](application-setup.md#worker-fleet-readiness)
reports local admission conditions. Checkpoint and journal evidence govern durable progress.

## Acceptance checks

| Boundary | Required result | Tests |
| --- | --- | --- |
| Notification attachment and revocation | A pending attach leaves the pass permit available. Shutdown joins and disposes a late subscription without starting a new pass after observing cancellation. | [Workload lifecycle](../test/Portia.Tests/Workloads/WorkloadLifecycleTests.cs) |
| Admission and catch-up | The worker stays within its pass limit. Readiness follows catch-up, and a healthy idle subscription uses its backstop. | [Pass admission](../test/Portia.Tests/Workloads/WorkloadPassAdmissionTests.cs) and [backstop](../test/Portia.Tests/Workloads/WorkloadBackstopTests.cs) |
| Retry and wakeup retention | Across 512 workloads failing in cohorts of four overlapping passes, every retry retains its own attempt count and releases its admission permit. Once the failures settle, retries retain no admission waiters or wakeup priority. A 256-entry wakeup queue defers overflow and admits an eligible cold pass after eight priority passes. | [Pass transitions](../test/Portia.Tests/Workloads/WorkloadPassTransitionTests.cs) |
| Pass inputs and cleanup | A new scope cannot change the stream pattern. An already loaded checkpoint is used for that pass. A disposal error preserves the primary processing failure. | [Workload lifecycle](../test/Portia.Tests/Workloads/WorkloadLifecycleTests.cs) and [pass checkpoints](../test/Portia.Tests/Workloads/WorkloadPassCheckpointTests.cs) |
| Journal acquisition | The probe scope closes before acquisition. A peer can proceed during backoff. Revocation stops further attempts and a lost acknowledgement preserves one ownership write. A fresh scope reloads progress before processing. | [Journal acquisition](../test/Portia.Tests/Workloads/WorkloadJournalAcquisitionTests.cs) |
| Durable start | A required journal outage pauses handler invocation. An idle healthy workload leaves the journal unowned. | [Operational execution](../test/Portia.Tests/Operations/OperationalExecutionTests.cs) and [journal acquisition](../test/Portia.Tests/Workloads/WorkloadJournalAcquisitionTests.cs) |
| Durable completion | Lost confirmation or failed cleanup after a native commit preserves the checkpoint and prevents reapplying committed work. | [Operational projection](../test/Portia.Tests/Operations/OperationalProjectionTests.cs) |
| Failure and status | Permanent failures stop replay, transient failures retry within budget, and status registration failures leave processing available. | [Retry audit](../test/Portia.Tests/Workloads/RetryAuditTests.cs) and [status hosting](../test/Portia.Tests/Workloads/ProcessorStatusHostingTests.cs) |

From the repository root, run these focused checks before extracting another part of the loop. The
command should report a passing run with zero skipped tests. Use the [contributing guide](../CONTRIBUTING.md)
to run the broker, Cassie, and crash integration tests for cross-process leases and checkpoint fencing.

```sh
dotnet test --project test/Portia.Tests/Portia.Tests.csproj -c Release \
  --filter-class '*WorkloadLifecycleTests' --filter-class '*WorkloadPassAdmissionTests' \
  --filter-class '*WorkloadPassCheckpointTests' --filter-class '*WorkloadJournalAcquisitionTests' \
  --filter-class '*WorkloadBackstopTests' --filter-class '*ProcessorStatusHostingTests' \
  --filter-class '*PassGateTests' --filter-class '*OperationalRecoveryTests' \
  --filter-class '*OperationalExecutionTests' --filter-class '*OperationalProjectionTests' \
  --filter-class '*OperationalStartAcknowledgementTests' --filter-class '*OperationalValidationAuthorityTests' \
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
identity when the driver enumerates it. Ownership acquisition performs one journal attempt per
step. A retry reports its next due time and retains the same owner session so a lost reply can
be reconciled by reading back the committed owner.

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
| Current constrained regressions | [Constrained fleet tests](../test/Portia.Tests/Operations/ConstrainedFleetIntegrationTests.cs) and [startup and recovery fixes](https://github.com/cntryl/portia/pull/564) | Constrained fleet cases passed at three, six, and nine workers in PR #562. Comparable elapsed times were not published. |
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
| Fenced handoff and replay | Suspend a pass after it reads progress, revoke its shard, then let a successor advance the checkpoint. Reject a late old model write, journal write, or reactor checkpoint. Repeat with both old-to-new and new-to-old handoffs. If a pass committed before losing its reply, the successor reconciles the recorded progress before running handlers. Drop and duplicate wakeups during handoff and verify checkpoint, projection rows, and replay-safe effects. |
| Logical visibility | Replica readiness and processor status report catch-up, retry, blocked execution, and ownership for the same logical workload. An idle key and a failed key remain distinguishable outside a live pass. Exercise operator inspection after owner movement. |
| Bounded work | Saturate the runnable set and provider pool, then release capacity. Scope counts remain at the admitted limit. Polling recovers coalesced signals, and the constrained fleet continues bootstrapping and making durable progress. |

First extract and exercise one scheduling transition with the existing `WorkloadPass`.
Next replace per-workload callback loops with bounded dispatch under the existing shard leases
and add mixed-host parity and failure qualification. Finally remove admission machinery made
unnecessary by the measured design. Keep resource limits in effect through the rollout.
[Pass transition](https://github.com/cntryl/portia/issues/609) ·
[Shard dispatch](https://github.com/cntryl/portia/issues/610) ·
[Admission cleanup](https://github.com/cntryl/portia/issues/611)

Third-party implementations of `IWorkloadCoordinator` migrate from a lifetime callback per
workload to owned partitions and bounded pass dispatch. Keep worker and provider ceilings and
the current component and bootstrap identities. When measurement supports removal of fleet hint
exchange, remove `FleetRunOptions.ShareAdmissionHints` and hint-specific status fields. Keep
ordinary admission counts. Retire pressure-only callbacks on `WorkerDependencyCapacity` if tests
show fixed ceilings and explicit provider refusal handling cover the same limits. Publish the
exact API and diagnostic changes with the migration, including Accounts and smoke consumers.

Keep checkpoint names, canonical stream patterns, rebuild generations, shard placement, and
operational journal keys. Reconstruct scheduling state from existing authority. Old and new
hosts may own different shards during rollout, with the same lease revocation and durable write
fences. Test a successor from either build resuming a checkpoint created by the other.
[Workload scheduling decision](design-decisions.md#schedule-bounded-passes-under-shard-ownership)
