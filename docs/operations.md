# Processor operations

Portia operations explain processor failures from durable execution evidence, preview a recovery,
record an operator's approval, queue execution for the owning worker, and report processing progress.
Applications own business invariants, participant outcomes, compensation, and reconciliation.
A committed processor checkpoint does not establish business consistency or business success.

## Operator access

Processor inspection, failure diagnosis, and recovery are system-operator capabilities. Application
users do not gain these permissions through access to ordinary commands, queries, or application MCP
tools. Set `PORTIA_SYSTEM_ADMIN_ROLE` to the role carried by authorized operator principals.
Missing or blank configuration denies access. The configured role must belong to an authenticated
identity, honoring that identity's role claim type. The same role check applies to status RPCs, local
status requests, direct operations API calls, and administrative HTTP/MCP entry points, including
administrative discovery.

Status inspection needs no application-defined authorizer. An existing `IOperationalAuthorizer`
can further restrict read access by scope. Durable diagnosis and repair operations require that
explicit policy, with separate `Read`, `Preview`, `Approve`, and `Execute` permissions. Holding the
operator role alone does not approve a repair or authorize its execution.

## Activation

Operations owns reactor checkpoints and adds synchronous completion receipts. Enabling both
independent checkpoint storage and operations in one host is rejected: each workload has one
checkpoint owner.
Every reactor must use the registered operational checkpoint store. Projectors retain their native
application repository and its transaction for both model data and progress.

```csharp
services.AddSingleton<IOperationalAuthorizer, ApplicationOperationsPolicy>();
services.AddPortia()
    .AddFitz(configuration.GetSection("Fitz"), fitz =>
        fitz.UseOperations("kv://application/portia/checkpoints"))
    // Register the application's requests, projectors, reactors, and workers as usual.
    .AddAdminMcpHttp();

app.MapPortiaAdminMcp();                 // /admin/mcp
app.MapPortiaRepairApprovals();          // /admin/repairs/{planId}/approve and /revoke
```

`AddAdminMcpHttp`, `MapPortiaAdminMcp`, and `MapPortiaRepairApprovals` are in the optional
`Cntryl.Portia.Operations.AspNetCore` package. Apply the host's authentication, authorization,
allowed-host, and endpoint conventions. Both mapped surfaces require an authenticated principal
holding the configured operator role. Operational
authorization defaults to deny until the host supplies `IOperationalAuthorizer`.

`OperationalAccess.Approve` must be absent from the operational agent's delegated credential.
Use a separate authenticated operator credential and policy for approval and revocation. Endpoint
authorization supplements the operational API's policy checks; calling the API directly cannot
bypass approval. Mutations require a stable authenticated subject (`ClaimTypes.NameIdentifier` or `sub`) and issuer.
Approval and execution records use Portia's `ActorAttribution` without copying claims or credentials.

## Diagnosis and recovery

All `IPortiaOperations` calls carry an actor and an exact `OperationalScope`. `Global` includes only
global workloads; use `OperationalScope.ForTenant(...)` for one tenant. An `OperationalTarget` also
identifies the registered processor, canonical bound stream pattern, and optional projection generation.
Opaque checkpoints must be supplied and compared unchanged.

During a fleet handoff, processor status reports the ownership wait, its cause, elapsed time, and
the next retry. Workload lock conflicts and stale revisions can become overdue when they reach
`PartitionStopTimeout`. Event 2007 records the escalation. Shared index conflicts stay journal waits.
Fleet event 1103 reports competitions, confirmed grants and releases, losses, and unconfirmed ends
per reconciliation. A shard grant authorizes the worker to compete for the journal. The journal's
owner session and checkpoint still fence writes. If the old client's transaction stays open, the
new worker cannot make progress until Fitz releases that lock.

1. Describe registrations and inspect scoped health and issues. Describing topology does not resolve
   application handlers, processors, or their constructor dependencies. The description is live. Recorded
   attempts do not copy it, so their size does not depend on how much the application registers.
   Generated subscriptions use the dispatch generator's handler selection order, including derived
   events and batch grouping. Manual dispatch, overrides, and opaque application dependencies have
   unknown coverage.
2. Trace a recorded attempt. Its source references, actual generated invocations, local request
   identities, execution IDs, result classifications, and available committed event references are
   processing evidence. Trace entries contain metadata only. The attempt's optional failure detail
   carries the underlying exception type and a validated provider code such as a five-character SQLSTATE.
   Additional trace detail is bounded and reports truncation. Remote effects and
   dependencies outside the observed execution remain unknown.
3. Preview an immutable repair plan. Preview invokes no application handler. The plan binds the
   failed attempt and failure revision, ordered source set, exact checkpoint, processing settings,
   target scope, and current owner session. Plans expire after five minutes by default.
4. Approve that exact plan through the operational API or POST
   `/admin/repairs/{planId}/approve`, with the target as a JSON body. POST `/revoke` revokes an
   unclaimed approval. Approval expires with the plan.
5. Execute the approved plan. This reauthorizes and queues one execution; duplicates return the
   same repair. Only the owning worker can claim it. The worker rechecks approval, expiry, ownership,
   failure revision, source identities, settings, and checkpoint before invoking handlers.
6. Verify the repair's status. `committed` identifies verified processing progress. For a resume
   after a source-read failure, the repair stays `running` through the read. If the read succeeds
   and finds the processor caught up, the repair is `resumed` at the existing checkpoint. If the
   source still fails after the allowed attempts, the repair is `failed` and the workload is blocked.
   `invalidated` means the plan no longer applies, and `indeterminate` preserves an outcome that
   could not be verified. Use the domain's recorded outcomes to verify business completion.

Retries replay the complete uncommitted unit with its original source events and stable effect IDs,
new execution IDs, the configured system reactor principal, normal downstream command authorization,
and bounded retry policy. Approval grants the recovery action. It does not grant business permissions.
A later terminal failure produces a new durable block and requires a new plan.

Each plan records the stable subject and issuer of its previewing actor. Set
`OperationalOptions.RequireDifferentRepairApprover` to require another actor to approve it. A
matching subject and issuer receives the same unauthorized result as any denied approval. Leave
the option disabled when one-person approval is part of the host policy.

## Failure and durability semantics

With operations enabled, terminal processor failures durably block that workload. Other workloads and
administration remain available. Coordinator and bootstrap failures retain their host-failure behavior.
Required journal outages pause handler invocation rather than running without durable start evidence.
Completed failures and retry counts survive ownership changes. Pending plans become invalid when
ownership changes, and interrupted attempts remain visible when automatic crash replay succeeds.
If ownership changes after a retry or source-read resume is claimed but before a durable processing
attempt starts, the repair becomes `indeterminate`. The replacement keeps the workload blocked for
a new recovery decision. Once an attempt starts, replay remains bound to its original source events.

The Fitz journal uses synchronous commits and short resource transactions. Attempt starts precede
application invocation. If a start's commit acknowledgement is lost, the owner reloads and confirms
that same attempt identity and source set before invoking handlers; it does not append another start.
Reactor completion, the original checkpoint key, and the repair receipt commit
atomically. A lost acknowledgement is resolved from that receipt before any replay. No operational
transaction remains open during application handlers.

Projectors commit data and checkpoints in their repository's native transaction. Operational
confirmation follows disposal of that transaction. A retry can settle a lost acknowledgement from
the matching confirmation receipt. After confirmation loss the worker reloads native progress; it never rewinds progress to satisfy an old repair plan. Unresolved historical evidence is
indeterminate. A confirmed commit followed by cleanup failure permits resume without reapplying the
committed unit.

Completed records default to thirty-day retention. Configure the window in the application's
`UseOperations` setup. Blocked incidents keep their detailed evidence by default. To release
that evidence on resolution or after a time limit, configure `IncidentEvidenceRetention`.

```csharp
fitz.UseOperations("kv://app/portia/checkpoints", options =>
{
    options.CompletedRecordRetention = TimeSpan.FromDays(30);
    options.IncidentEvidenceRetention = TimeSpan.FromDays(90);
});
```

The owning worker applies retention during polling, including when there are no new events.
Expiration keeps the block, attempt outcome, and last confirmed checkpoint. An expired incident
whose exact sources have been discarded requires an approved resume. Running repairs retain the
evidence they need through completion. Source payloads stay in the application event store.

Processor execution status distinguishes an admission wait from an active operation. The stage
identifies the current operation, `HoldsPermit` reports whether it holds a worker slot, and
`LastProgressAt` reports the last confirmed batch in the current ownership session.
An operation with no recent activity appears as `long_running`.
The threshold defaults to 30 seconds and can be changed with `PortiaWorkerOptions.StallThreshold`.
The status does not cancel work or change checkpoint recovery.

Fitz stores operational evidence as immutable entries in sortable key ranges, with a small journal
head that fences writes. During a pass, the worker can reuse evidence from the same durable
revision and owner. An ownership change, repair, or uncertain acknowledgment causes the worker
to reload the changed revision. Checkpoint advancement, completion evidence, and block notifications still
commit together for reactors. Expiration deletes obsolete fact ranges in the journal transaction.
Journal and scope index heads use a versioned format. Portia rejects unsupported encodings.

If Fitz refuses a journal write due to size, the worker tries to record a compact block with reason
`journal_size_limit`. A refused attempt start invokes no handlers. A refused reactor completion
preserves the old checkpoint and original replay sources. A native projector commit remains
authoritative. If ownership or the compact block cannot fit, the worker reports a Fitz configuration
error and stops processing that workload until restarted.

### Recovery after a worker exits

The replacement needs a fresh shard grant and journal ownership before it can commit. A failed
processor pass ordinarily keeps its shard assigned while the worker retries or awaits repair. On
worker exit, Fitz releases or expires the previous lease. Recovery time depends on lease loss
detection, fleet settling and reconciliation, any previous journal lock, admission, and any
persisted retry delay. `PartitionStopTimeout` bounds the revoked callback's time to stop. Checkpoint
catch-up also depends on the backlog and provider availability.

| Durable evidence at interruption | Behavior on the replacement |
| --- | --- |
| No durable attempt start for an ordinary pass | Load the authoritative checkpoint and read the next unprocessed events. |
| A running attempt at the current checkpoint | Record the attempt as interrupted and replay its original source set. Reactor replay can repeat an external effect. Use the same effect identity and reconcile with the participant that can confirm it. |
| Native projector data and checkpoint committed before journal confirmation | Resume from the native checkpoint. Preserve uncertain historical confirmation as indeterminate. |
| Reactor completion acknowledged or recoverable from its durable receipt | Use the atomically committed checkpoint and receipt to resume after the completed batch. |
| A retryable failure with budget remaining | Keep its recorded failure count and observe its retry eligibility. Resume automatically once eligible and dependencies are available. |
| A terminal block, exhausted attempts, or a claimed repair interrupted before its durable attempt start | Keep the block and use the operator preview, approval, and execution flow. A repair interrupted after its durable start can replay its recorded sources. |
| Recorded replay sources are unavailable or no longer match | Stop before invoking handlers. Restore the source evidence or use the approved repair flow to decide how to resume. |

Use `GetProcessorStatus` to compare the committed checkpoint with its source target, check for a
block or retry, and see whether an owner was observed. Check the fleet lease inventory for shard
placement. To verify a journal handoff, compare the top-level `OwnerSession` returned by
`IPortiaOperations.InspectProcessorAsync` before and after acquisition. The session on
`Attempt.OwnerSession` identifies the worker that started that attempt. A blocked attempt can
still name the previous owner. A caught-up workload can defer journal acquisition until work arrives.

A ready replica may still have recovering or blocked processors. For a cross-aggregate workflow,
verify the participants' authoritative outcomes and the application's recorded resolution separately.

## Block notifications and safe failure detail

Register one scoped `IOperationalBlockObserver` and opt in to each exact scope. The following
configuration enables delivery for global workloads and the tenant named `north`.

```csharp
services.AddScoped<IOperationalBlockObserver, IncidentObserver>();
services.AddPortia()
    .AddFitz(configuration.GetSection("Fitz"), fitz =>
        fitz.UseOperations("kv://application/portia/checkpoints", options =>
            options.BlockNotificationScopes =
            [
                OperationalScope.Global,
                OperationalScope.ForTenant(new TenantId("north"))
            ]));
```

Call `AddWorkers()` on the hosts that deliver notifications. Shared operations setup on API hosts
supports scoped reads and journal writes, with dispatch hosted by workers.

Upgrade all writers for a journal before enabling notifications. Configure the same scopes on all
replicas writing that journal and keep each scope enabled until its pending deliveries have drained.
When a scope is enabled, Portia backfills active blocks. A record or clearance commits synchronously
with its journal transition. A reactor's confirmed clearance shares its checkpoint transaction.
For projectors the operational confirmation follows the native repository commit. The caller can
inspect the committed journal and authorized health while the observer is offline. Health reports
unacknowledged deliveries, deliveries retrying after callback failure, and the oldest pending
lifecycle timestamp for the exact scope.

Portia creates a fresh dependency-injection scope for each callback. Deliveries are ordered within a
target and can lag the workload. The worker limits concurrent target deliveries and rotates
through the discovered targets. A callback failure delays that target's head with bounded backoff
while other targets keep dispatching. The unacknowledged delivery survives process restart and
attempt-history pruning. A callback may run again if an external effect succeeded before Portia
acknowledged it. Honor the callback cancellation token and make external effects idempotent using
`notice.DeliveryId(OperationalBlockEvent.Recorded)` or
`notice.DeliveryId(OperationalBlockEvent.Cleared)`, respectively.

For incident tickets, correlate both events by target, attempt ID, and failure revision. Reuse that
correlation when opening or updating the ticket after replay, and use the clearance reason and repair
plan ID to record the operational resolution. A replacement first clears the old ticket's block and
then records the new block with its own identity. A clearance also occurs for an approved resume or
interrupted repair scheduled for replay. Reconcile business completion using authoritative application
outcomes.

Authorized inspection and causality traces expose safe failure detail when the attempt recorded it.
By default the diagnostic contains the exception type and validated provider code, with an empty
message field. Workload failure decision logs carry the same type and code. Hosts may register a
thread-safe singleton `IOperationalFailureRedactor` to supply an approved message. Portia truncates
it to 1 KiB UTF-8 without splitting a Unicode code point. If the redactor throws, the original failure is recorded
with an empty message. The diagnostic stores no stack trace or raw exception, and the structured
workload failure log excludes the diagnostic message.

## Administrative MCP isolation

The administrative tools are `describe_application`, `get_system_health`, `list_issues`,
`inspect_processor`, `trace_causality`, `preview_repair`, `execute_repair`, and `verify_repair`.
There is no approval tool. Every call supplies an exact scope; traces also require a recorded attempt.

V1 requires stateless Streamable HTTP. The SDK's per-request options callback selects the surface from
trusted endpoint metadata. Administrative requests replace application tools, handlers, filters,
resources, prompts, raw request handlers, and capabilities. Application fallback handlers cannot be
reached from the administrative endpoint. Shared stateful HTTP configuration is rejected.

## Executable qualification

Broker-free tests cover policy enforcement, exact approval, invalidation, duplicate execution,
atomic receipts, lost acknowledgements, interruption, changed sources, journal outages, projector
authority, generated topology, and cross-surface MCP calls.

`OperationalJourneyIntegrationTests` uses real Fitz effects, restarts the owning worker while blocked,
approves and verifies recovery, checks independent workload progress, and projects committed effects
into Cassie. Run it with the [Fitz and Cassie integration environment](../CONTRIBUTING.md#provider-and-host-tests).

```shell
dotnet test --project test/Portia.Tests -c Release --filter-class '*OperationalJourneyIntegrationTests'
```

The `DurabilityIntegration` group owns an isolated Fitz container and named persistent volume, uses an executable
test worker to reach controlled interruption points, kills that process, recreates the broker, and
asserts preserved failures, interrupted attempts, source identities, effect deduplication, and progress.
It requires Docker and cleans up its own resources. The ordinary tmpfs Fitz fixture and memory Cassie
fixture qualify their respective integration behavior, not persistence across server recreation.

Operations does not infer business obligations, provide business consistency verdicts, compensate
effects automatically, skip or quarantine events, administer projection promotion, or simulate business
workflows. See [validation authority](validation-authority.md) for application-owned outcome validation.
