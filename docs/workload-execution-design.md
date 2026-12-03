# Workload execution design

Split the hosted workload loop along the boundaries that can fail independently. Keep the application
registration, coordinator contracts, provider checkpoint formats, and operator controls intact.
This is the target internal design. Each extraction should preserve the existing processing contracts
and close any gap with a regression test before the next extraction.

The status endpoint and notification lifetimes have separate implementations. The worker still
coordinates scoped passes and journal preparation in one loop.

## Ownership and execution

The coordinator grants one ownership callback for a workload identity and signals revocation through
its cancellation token. Each callback owns its bound event-stream pattern, retry state, optional
operational session, notifications, and status registration. Bind the same concrete pattern in each
fresh pass scope and reject a different pattern before invoking handlers. A broker lease controls
placement. The native checkpoint comparison and the operational owner check fence durable writes.

The admission gate limits concurrent work in one worker. A pass gets one permit, creates one scope,
reads authoritative progress, and runs one bounded batch. Dispose the scope before returning the
permit, including when a handler or cleanup fails. Keep idle waits, retry delays between passes, and
optional transport setup outside that budget. Carry forward a next action for the owned workload
such as continue immediately, wait for a source wakeup, retry, or wait for repair. A successful
bounded pass can request immediate continuation while work remains.

## Durable progress

A healthy idle workload can inspect its native checkpoint and journal without acquiring journal
ownership. Work with events or pending recovery acquires its session and checks the current native
checkpoint before it runs. A native checkpoint read before journal acquisition is only a probe.
When operations are enabled, persist the required attempt start before calling a handler. Required
journal failures hold that workload until its authority can be established.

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
Readiness records the first successful catch-up after the configured notification transport
has attached, or after the first catch-up in polling mode. It lasts for the ownership callback.
Status and readiness summarize observed progress and never authorize processing or durable completion.

## Refactor sequence

1. Pin the ownership and failure boundaries with tests at the hosted-worker entry point. Cover pass
   admission, blocked notification attachment, cancellation during attachment, source identity,
   primary failures during cleanup, and processor progress during status registration failure.
2. Separate the notification lifetime and the scoped pass executor. Return the next disposition from
   each pass so the worker loop sequences admission, execution, and waits. Keep journal operations
   required for a batch in its durable execution path.
3. Isolate journal preparation from the admitted batch. The current implementation can hold a
   permit while it retries a required journal transition. A subsequent change can yield the permit
   after disposing the scope when preparation has invoked no handler. A retry after handler work
   needs the original attempt identity and reconciliation state, with tests proving it cannot start
   another attempt solely because a receipt is delayed.

## Acceptance checks

| Boundary | Required result | Tests |
| --- | --- | --- |
| Notification attachment and revocation | A pending attach leaves the pass permit available. Shutdown joins and disposes a late subscription without starting a new pass after observing cancellation. | [Workload lifecycle](../test/Portia.Tests/Workloads/WorkloadLifecycleTests.cs) |
| Admission and catch-up | The worker stays within its pass limit. Readiness follows catch-up, and a healthy idle subscription uses its backstop. | [Pass admission](../test/Portia.Tests/Workloads/WorkloadPassAdmissionTests.cs) and [backstop](../test/Portia.Tests/Workloads/WorkloadBackstopTests.cs) |
| Pass inputs and cleanup | A new scope cannot change the stream pattern. An already loaded checkpoint is used for that pass. A disposal error preserves the primary processing failure. | [Workload lifecycle](../test/Portia.Tests/Workloads/WorkloadLifecycleTests.cs) and [pass checkpoints](../test/Portia.Tests/Workloads/WorkloadPassCheckpointTests.cs) |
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
  --filter-class '*OperationalExecutionTests' --filter-class '*OperationalProjectionTests' \
  --filter-class '*RetryAuditTests'
```
