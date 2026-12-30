# Processor operations

A projector or reactor recovers from one thing: its committed checkpoint. This page explains what
commits, what can run again, what happens when a processor fails, and how to bring it back.

A committed checkpoint shows how far processing got. It does not show that a business operation
succeeded. Applications own participant outcomes, compensation, and reconciliation.
[Validation authority](validation-authority.md)

## What commits and what can repeat

| Processor | One successful batch commits | If the batch fails or the worker stops |
| --- | --- | --- |
| Projector | Its rows and checkpoint, in one transaction | Nothing from the batch is kept. It runs again from the previous checkpoint. |
| Reactor | Its checkpoint, after every effect in the batch succeeds | The checkpoint moves up to the event that failed or was interrupted, and that event runs again. If the worker crashes or loses its shard lease, the checkpoint does not move and the whole batch can run again with the same effect IDs. |

A batch handler is one unit: if it fails or is interrupted, its whole batch runs again.

A reactor asked to stop has two seconds to save the events it handled. If the save fails or takes
longer, the batch runs again as it does after a crash. A reactor that lost its shard lease saves
nothing, because another worker may already have started from the stored checkpoint.

An idle processor reads its checkpoint and commits nothing.

A reactor's effects happen outside the checkpoint commit, so make each effect safe to repeat. Pass
`context.CreateEffectId(...)` to the receiver and let the receiver recognize a duplicate. If a
receiver cannot do that, set `MaxBatchSize = 1` so that a crash or a lost lease repeats at most one event's effects.
`UseReactorProcessing` sets it for every reactor at once.
[Reactions](projectors-and-reactors.md#reactions)

Every write compares the stored checkpoint with the one the pass started from. A worker that
finishes after its replacement has moved on is rejected, and its projector rows roll back.

### Choose reactor checkpoint durability

```csharp
fitz.UseKvCheckpoints("kv://application/portia/checkpoints")
```

Checkpoints are buffered by default. A broker crash can lose the most recent ones, and a lost
checkpoint is only a replay: the batches behind it run again with the same effect IDs, as they do when a
worker crashes. Pass `KvDurability.Sync` to make each batch wait for storage first. That narrows the
replay after a broker crash and does not remove it, and with cloud storage every batch then waits for
object storage. Projectors use their repository's own setting.

## When a processor fails

1. **Temporary failure.** The worker retries with exponential backoff, starting at `PollInterval`
   and capped by `MaximumFailureDelay`. Each retry uses a new scope and reloads the checkpoint. The
   wait holds no worker slot.
2. **Permanent failure.** A permanent failure, or `FailureAttemptLimit` failures in a row, stops the
   workload. Portia never skips the event or moves the checkpoint past it.

What a stopped workload does to the rest of the worker depends on how the host assigns work:

| Coordinator | After a permanent failure |
| --- | --- |
| Fitz fleet, or another `IWorkloadPartitionCoordinator` | Only that workload is suspended. Wakeups and polling do not restart it. Its peers keep running. |
| `UseSingleProcessWorkloads()`, or another `IWorkloadCoordinator` | The worker stops with `WorkloadFailureException`. By default .NET then stops the host, so its supervisor can restart it. |

A failure that leaves the process unsafe, such as running out of memory, always stops the worker.

A suspended workload runs again when it is assigned again: its worker restarts, its shard moves to
another worker, or its tenant stops and starts. A fleet rebalance can therefore retry it before
anyone has fixed the cause. It then fails and is suspended again, with its checkpoint unchanged.

## Diagnose and recover

1. **Find the failure.** Read the processor's [status](projectors-and-reactors.md#operator-inspection-of-a-projector-or-reactor).
   A suspended workload reports the phase `blocked`, the failing stage, a safe reason, the failure
   count, and the next action `inspect_and_restart_worker`. The worker logs event 2001 for every
   failure with the component, stage, attempt, decision, exception type, and provider code such as a
   SQLSTATE. Neither includes the exception message, because it can contain application data.
2. **Check progress.** `Progress` compares the committed checkpoint with the source. For a reactor, an
   unchanged checkpoint with pending events means that processing is not advancing. A projector can also
   be idle in that state, because it [passes unrelated events](projectors-and-reactors.md#bulk-handling)
   without saving a checkpoint. Check its phase before you act.
3. **Fix the cause.** Restore the dependency, correct the data it depends on, or deploy a fixed
   handler. For a reactor, find out which effects of the failed batch already reached their receivers.
4. **Restart the worker.** Processing resumes after the last committed batch. There is no repair or
   approval step.
5. **Confirm the result.** Wait for the checkpoint to pass the event that failed. Then check the
   participants' recorded outcomes for the business result.

`waiting_for_event_schema` is not a failure. The worker has found an event version it cannot read.
Deploy a reader that supports it.
[Worker deployment](application-setup.md)

For a versioned projector, `PreparingVersion` identifies a database failure while preparing to
replay. `ActivatingVersion` identifies a failure while making the rebuilt model available to reads.
After either failure, the worker reloads the committed checkpoint before retrying under its current
ownership. A committed batch is kept when only activation needs another attempt.
If a due retry is parked behind a saturated dependency lane, its phase becomes `waiting_for_dispatch`
with reason `dependency_lane`. Its failure count stays visible while it waits.

### When a commit's outcome is unknown

A commit can succeed after its reply is lost. Status reports `commit_outcome_unknown`, and the retry
reloads the stored checkpoint before it runs anything. If the commit succeeded, processing continues
after it. If it did not, the batch runs again.

### After a worker exits

A replacement starts when Fitz releases or expires the old worker's shard lease and the fleet
settles. It loads the stored checkpoint and reads the next events. Time to recover also depends on
the backlog, worker capacity, and any transaction the old worker left open. Keep Fitz's idle
transaction limit below `PartitionStopTimeout`. [Fitz setup](fitz.md)

| When the worker stopped | What the replacement does |
| --- | --- |
| Asked to stop during a reactor's batch | Continues with the first event the old worker did not finish. A batch handler's batch runs again. |
| Crashed or lost its shard lease before the batch committed, or stopped during a projector's batch | Runs the whole batch again. A reactor's completed effects repeat with the same effect IDs. |
| After the commit, before the reply | Continues after the batch. |
| During a retry delay, or while suspended | Starts at the committed checkpoint with a new failure count. |

## Slow and waiting processors

`host_memory_critical` means the worker can process one pass at a time. `host_memory_emergency`
means new passes are waiting for a measured reserve. Queries can serve the last committed view
with its usual freshness status. Lease renewals and the existing checkpoint fences still apply.
Reclaim logs report observed headroom before and after collection, managed bytes, and managed
committed bytes. Use those readings and the cgroup usage gauge to distinguish a shortage of
container headroom from managed allocations that collection can reclaim.

Processor status separates waiting from working. The stage names the current operation, `HoldsPermit`
shows whether it holds a worker slot, and `LastProgressAt` is the last batch confirmed since this
worker took ownership. Work with no recent progress reports `long_running` after 30 seconds. Change
that with `PortiaWorkerOptions.StallThreshold`.

Work that runs past the threshold gives its worker slot and dependency capacity back and keeps running.
It can be waiting for other work on the same worker, which could otherwise never start. This applies to
projectors, reactors, bootstraps, and scheduled requests. The worker logs event 2007 for a bootstrap and
2008 for a processor.

A stalled projector still counts against the declared pool size while its pass can hold a connection,
including through batch disposal. The detached reservation ends before DI scope cleanup.
If other projectors wait and none has got a connection for a whole threshold, the worker requests
rollback of the oldest eligible batch and logs event 2009. A clean rollback retries with a longer
allowance without counting as a failed attempt. Processing failures, uncertain commits, and cleanup
errors use the normal failure handling. Reactors, bootstraps, and scheduled requests can already have
had effects, so the worker lets them continue.

- **More can run at once than `MaxConcurrentPasses`.** Work past the threshold no longer counts. For
  reactors, bootstraps, and scheduled requests it does not count toward a declared
  `WorkerDependencyCapacity` either. If many handlers can be slow together, limit the work inside the
  handler and give its calls a timeout.
- **Do not wait inside a handler.** Return `Pending` from a bootstrap prerequisite, or react to the event
  you need. Waiting work then holds nothing, and nothing has to wait for the threshold.
- **Two handlers that wait for each other never finish.** They stop blocking other work and report
  `long_running`, but only a change to the handlers resolves the cycle.

## Operator access

Processor status is for system operators. Access to ordinary commands, queries, or application MCP
tools does not grant it. Set `PORTIA_SYSTEM_ADMIN_ROLE` to the role your operators carry. The role
must be on an authenticated identity, and a missing or blank setting denies everyone. The same check
covers status RPCs and local status requests.

To restrict operators further, for example by tenant, add a policy. It runs after the built-in check
and can only deny:

```csharp
services.AddPortia().AddRequestAuthorizer<OperatorScopePolicy>(AuthorizationStage.ResourceAccess);
```

`OperatorScopePolicy` implements `IRequestAuthorizer<GetProcessorStatus>`. Register it on workers and
on any [independent status
reader](projectors-and-reactors.md#operator-inspection-of-a-projector-or-reactor).

## Executable qualification

- [Workload recovery](../test/Portia.Tests/Workloads/WorkloadRecoveryTests.cs) covers suspension
  beside running peers, resuming after a restart, one commit per batch, and cleanup failures.
- [Shard dispatch](../test/Portia.Tests/Workloads/ShardDispatchTests.cs) covers a workload that stays
  suspended until it is assigned again.
- [Durability](../test/Portia.Tests/Durability/DurabilityIntegrationTests.cs) kills a worker
  on each side of its checkpoint save, with and without recreating the Fitz broker on its volume. It
  needs Docker and removes what it creates.
- [Constrained fleets](../test/Portia.Tests/Fleet/ConstrainedFleetIntegrationTests.cs) lose a
  worker and reject its stale writes while the others catch up.
