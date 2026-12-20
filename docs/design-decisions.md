# Design decisions

This page records why Portia's less-obvious boundaries exist, what the framework enforces, and
what remains application-owned. It describes current behavior rather than a future roadmap.

## Batching is the normal processor path

Projectors and reactors process one ordered batch path. Single-event handlers select batches of one;
batch handlers select a configured bound. This avoids separate correctness paths while retaining an
explicit commit boundary. Generated dispatch and processor tests enforce ordering and checkpoint
behavior. Applications choose a batch size based on how many backend operations each event causes.

## Projectors are pure; reactors cause effects

A projector's writes and its checkpoint commit atomically, so an effect it causes outside that
transaction can repeat after a failed commit and during a rebuild. A projector
reads events and writes its own projection. Reactors own effects that cannot join the
projection transaction, and are checkpointed separately because of it. `PORTIA100` warns when a
projector takes a known effect dependency. It deliberately remains a best-effort heuristic rather
than claiming to prove arbitrary application behavior.

Keep the event-to-state decision in a pure application function when it can be tested
independently. The projector can also maintain several rows, use a native merge, or perform
other operations within its batch. Those writes and progress share the provider's atomic
commit. Application-owned interfaces let a test replace only the required dependency. They
also let query handlers avoid receiving transaction and checkpoint methods. The
[Accounts projector](../example/src/Acme.Accounts.Core/Features/Accounts/Projectors/AccountProjector.cs) illustrates
the split between a pure reducer and transactional I/O.

## Read-model storage is first-party optimized and userland pluggable

Portia owns projection execution and its atomic checkpoint contract, not a universal storage or
query abstraction. Cassie is the intended first-party read-model engine for native SQL, graph,
time-series, and vector models. It must implement the same public projection boundary available to
an application-owned PostgreSQL, Snowflake, or other repository; no Cassie-only runner or weakened
checkpoint semantics are permitted.

An application store adapter implements `IProjectionStore` behind its port, participates in an `IProjectionBatch`,
and uses its backend's native client, schema, and query model. If its data mutations and checkpoint
cannot commit atomically, the integration is an at-least-once reactor effect instead of a
transactional projector. This distinction keeps additional stores easy to add without reducing all
read models to a lowest-common-denominator DSL. The accepted three-layer product boundary and its
delivery gates are recorded in [platform vision](platform-vision.md).

## Reactors model effects, not only commands

A reaction may dispatch a command or invoke an integration gateway directly. Commands are the
best fit for reusable application behavior that benefits from Portia's request handler and
authorization pipeline. Direct calls are the better fit for effects inherently caused by the
event. Send the command with its reaction context to preserve causation. Forward the command
result when that outcome completes the reaction's required work. A recorded refusal can instead
require a follow-up command to reject or compensate the parent operation. Return processing
success after the required outcome is durable. Portia applies bounded retries to transient
processing failures and faults immediately on permanent failures.

Reactor processing is at least once by design. Effects run before the checkpoint commits, so a
worker interruption in that window can replay effects that already completed. The operational
completion receipt covers the checkpoint and journal. Portia supplies an effect ID helper and
checkpoint recovery. The application owns deduplication, delivery tracking, and
reconciliation of unknown outcomes at the participant that can confirm them. A review should verify
that replay preserves the effect identity and that the receiving application or integration can resolve
duplicate and ambiguous deliveries. See [reactions](projectors-and-reactors.md#reactions) and
[processor operations](operations.md#failure-and-durability-semantics).

## Fitz queues provide best-effort delivery across crashes

Fitz acknowledges queue operations without waiting for background persistence to keep flushes off the
response path. Portia's asynchronous HTTP `202` reports that Fitz accepted the enqueue and carries
the request ID. A broker crash can lose an accepted request or redeliver one whose consumer
acknowledgement did not survive. Use the queue directly for work that may be dropped or regenerated.
For work that must survive a crash, commit the obligation in an owning aggregate's event stream
and use a reactor to drive or regenerate delivery with the same business operation ID. A review
should verify that the caller-facing acceptance and recovery path match the required durability.
See [queue acceptance and crash recovery](fitz.md#queue-acceptance-and-crash-recovery).

## Portia wraps Fitz when it adds a framework guarantee

Portia owns behaviors that cross a framework boundary, such as checkpoint atomicity, execution
authorization, and fenced workload ownership. Applications can use the managed application client
through `IFitzClientAccessor` for their own Fitz operations. This supersedes the blanket wrapper
direction in #400. Existing public surfaces migrate in the planned breaking releases.

| Fitz primitive | Portia's current boundary | Direction |
| --- | --- | --- |
| Leases | `IPartitionLeaseCompetitor` adapts lease execution for hosted work. The workload coordinator and bootstrap add ownership, fencing, and scoped execution. | Keep the workload and bootstrap guarantees. Narrow the primitive adapter to its hosting callers and use the managed client for application-owned leases. |
| Queues | The typed publisher and runner preserve the request identity, bind tenant routing, validate actors and authorize at execution, and settle each reservation. | Keep the request queue contract and its conformance coverage. |
| Notices | The request notice wrapper authenticates and dispatches transient fan-out. The event-store notifier wakes processors that recover from committed progress. | Retire the request notice wrapper through migration. Keep event wakeups with the event-store adapter. |
| RPC | The generic sender distinguishes completed requests, confirmed non-dispatch, and unknown outcomes. The processor-status client uses authenticated RPC to reach a shard owner. | Keep processor status behind its operations port. Retire the generic application sender after migration. |
| KV | `FitzKvProjectionStore` commits model writes with progress. `FitzKvCheckpointStore` and the operational store preserve their checkpoint or journal contracts. | Keep those guarantees. Use the managed KV client for application-owned storage and key formats. |
| Streams | `FitzEventStore` adds typed event metadata, conditional stream appends, and checkpoint-compatible reads at physical positions. | Keep event storage and replay abstractions. Use the managed stream client for application-owned streams. |
| Schedules | The typed scheduler binds the route and schedule definition. The worker can validate a firing and hand it off to a queue with the original request metadata. | Keep the authorized queue trigger. Use the managed schedule client for administration and application-owned live signals. |

Use focused doubles at the application port or the framework rule being tested. Provider
integration tests exercise the native transport contracts. [Request transport decisions](scope.md#request-transport-decisions)
· [Lease adapter migration](https://github.com/cntryl/portia/issues/607)

## Fitz notifications are wakeups

Fitz stores the authoritative event stream and can notify processors that work may be available.
Notifications reduce latency; they are not proof that the local view is current. A subscribed
processor passes when woken, so an idle processor makes no broker requests. Each worker holds one
subscription per tenant realm and routes a commit to the patterns its stream matches. Portia treats
a client reconnect and a subscription overflow as gaps that wake every affected processor, and a
jittered `BackstopInterval` sweep (10 minutes by default) rereads durable state for anything else.
A lost notification therefore delays work by at most that interval; it never loses work.

## Authentication boundaries differ; authorization does not

HTTP establishes a principal through ASP.NET Core. Token-bearing Fitz transports validate the
carried credential when work executes. Both then dispatch through `IRequestBus`, where the same
permission and authorizer pipeline runs. Adapters may authenticate differently but cannot define
an alternative authorization path.

## Guards are preflight; aggregates remain authoritative

Authorization decides whether the actor may attempt an operation. Pipeline behaviors wrap an
operation. A unary `IRequestGuard<TRequest>` instead checks asynchronous surrounding state at the
innermost handler boundary and can return an ordinary expected failure. Keeping those roles
separate makes the execution order explicit: authorization, behaviors, guards, then handler.

A guard may use a read model to reject work cheaply, but that read can become stale immediately.
Domain policies therefore remain in application aggregates and value objects, and optimistic
concurrency remains authoritative. Portia supplies no domain-policy DSL and does not cache guard
outcomes across retries. Streamed requests run the same guard stage before their first item; an
outer behavior that does not invoke its continuation skips both guards and the handler.

## Cross aggregate reads are advisory and outcomes establish authority

Cross-aggregate reads are allowed for proactive validation. Local invariants remain authoritative
only inside the aggregate's atomic consistency boundary. Choreography must subsequently confirm
cross-aggregate business assumptions through the participants' authoritative commands and committed
outcomes. A successful advisory check never removes this obligation.

Failed outcome validation must reject, compensate, or explicitly flag the business operation for
intervention. Preserve pending and unknown outcomes until they are resolved. The
[validation authority model](validation-authority.md) defines these roles, the Order/Inventory
example, and the distinction between a business rejection and an incomplete processing attempt.

## Audits are a separate durability boundary

An audit records that something was attempted or refused; it changes no aggregate state. Audits
append to their own session stream so they never compete with commands for optimistic concurrency,
and Portia does not offer atomic commits across streams. One operation therefore changes state or
audits, never both, and two durability boundaries are two executions.

That boundary also answers where soft policies live. A lockout window, rate limit, or cooldown is a
time-bounded question answered from history, not an invariant: the aggregate audits the attempt, a
projection computes the window, and a guard reads it before the handler runs. A stale read lets one
extra attempt through, which is what a soft policy tolerates. Aggregate state is for invariants that
must never be violated, such as an account disabled until an administrator re-enables it.

## Fail-closed authorization is a composition decision

`RequireAuthorization()` is opt-in at the composition root, so existing applications keep their
behavior and request contracts stay free of authorization attributes. Public requests are named
there with `AllowAnonymous<T>()`, which accepts request families. An unprotected request under the
requirement is a composition mistake rather than an access decision, so hosted startup rejects it and
dispatch throws instead of returning `Forbidden`, which would disguise the mistake as a denial.

## Request contracts and transport exposure are separate

Request types retain their input and result shape, stable wire identity, and relevant
business intent. Ingress composition names where the request is exposed. The handler's
actor policy grants dispatch access explicitly and fails closed when missing.
[Request contracts and exposure](request-policy-design.md#request-contracts-and-exposure)

## One authorization policy protects each request

The mandatory actor check precedes declared permissions and ordered application authorizers.
All checks must succeed before behaviors, guards, or the handler run. Actor evidence stays
immutable for the execution. A denial remains visible at the authorization boundary.
[Fail-closed request authorization](request-policy-design.md#fail-closed-request-authorization)

## One tenant directory decides application participation

Use one tenant directory for admission and workload existence. The request selects a
target tenant. Independently, the actor and resource policy authorize access. Fleet
placement uses its own ownership fence.
[One tenant directory for participation](request-policy-design.md#one-tenant-directory-for-participation)

## The executor owns mechanics; the handler owns the decision

Aggregate methods decide what happened and produce pending records. The handler's operation chooses
the caller's `Result` and, independently, whether everything the operation produced commits or is
discarded. `IAggregateExecutor` hydrates, invokes, and carries out that one decision atomically; it
never selects the aggregate, interprets the result, retries a conflict, or coordinates aggregates.
An operation either changes state or audits, never both, so each commit is one atomic stream write.
The repository stays a persistence abstraction.

## MCP is another Portia ingress, not another application model

Applications declare MCP tools, resources, and prompts beside request handlers with
`AddMcpTool<TRequest>()`, `AddMcpResource<TRequest, TOut>()`, and `AddMcpPrompt<TRequest, TOut>()`, then
activate that shared catalog at a host boundary with either `AddMcpStdio()` or the explicit
`AddMcpHttp()` plus `MapPortiaMcp()` pair.
There is no second composition root, MCP-specific handler, or runtime assembly scan. `ICallable`
gates RPC, queue, and MCP ingress, while an HTTP route is opted in by its `MapPortia*` call; the request discriminator supplies the stable default
tool name; its XML summary supplies the model-facing description; and the existing application JSON
shape is the entire input. Explicit metadata overrides presentation only and never authorization.

An invocation binds the generated request and enters the same `IRequestBus` pipeline used by other
Portia receivers. HTTP authentication or an explicit stdio `IMcpActorProvider` owns identity.
`RequestRoute` continues to describe routing transports and does not manufacture MCP parameters.
Resource/prompt visibility protects discovery and guessed lookups; the application's authorizers
still decide tenant and object access on every dispatch. Sampling, elicitation, streaming requests,
queues-as-tasks, and schedules-as-tools remain unsupported until they have native Portia semantics.

## Fitz owns distributed workload leases

Fleet admission is advisory. A joining worker uses the lowest fresh target for each dependency
among up to 128 sampled live peers in the same membership selector, bounded by its own ceiling.
Different workers sample different peers, so lower targets can propagate across a large fleet over
successive refreshes. Each worker refreshes a versioned Fitz KV record at reconciliation cadence.
Peer reads are capped at 128 records per exchange. Smaller client frame limits use one record per
read because reply sizes are unknown before the read. A record
must match the lease incarnation and acquisition time and expires logically after three intervals.
Cleanup scans a bounded page. Sustained lower peer targets reduce local targets gradually. Missing
hints leave local admission in control. Concurrent cold starts can still exceed a shared connection
limit. Only leases place work, and durable checkpoints and ownership fences still govern commits.

See [workload execution design](workload-execution-design.md) for the worker boundaries and the
order in which to refactor them.

Portia uses Fitz lease inventory to assign work across the fleet. Workloads are owned through a
fixed set of `FleetRunOptions.ShardCount` shard leases (256 by default), so lease traffic does not
grow with tenants or processors. A shard runs all its workloads; one failing workload restarts on
its own without releasing the shard. Portia does not reinterpret Fitz's broker-local lease token as
a durable application fencing protocol: a revoked worker's late commit is rejected by the
projector's checkpoint check inside its KV transaction, by the operational journal's owner check, or
by the conditional reactor checkpoint. If revoked shard work ignores cancellation, Portia fails the
runner and host after a bounded interval instead of knowingly allowing replacement work beside it.
An unavailable lease inventory keeps owned shards running, since their leases keep them exclusive;
an inventory that no longer lists the worker stops them.

Fitz leases belong to live sessions. On confirmed session loss, Portia cancels the running callback
and resumes work only after a fresh grant; it never treats a reconnect as proof that the previous
grant survived. A short process pause that stays inside the lease term keeps its current grant, and
constrained fleet qualification checks that renewals continue under CPU and memory pressure. An
owned `AddFitz(ClientConfig)` setup gives coordination its own connection. A borrowed `FitzClient`
shares its connection for coordination unless the application supplies `UseCoordinationClient`.

## Tenant scope decides workloads; tenants place shards

Tenant scope decides which logical tenant workloads exist. Placement is tenant-affine: a per-tenant
workload belongs to shard `hash(tenant) % ShardCount`, so a tenant's processors move between workers
together, and a global workload is placed by its name. Placement is an ownership rule only; it never
becomes an authorization or storage-partitioning rule. Workload and fleet tests cover addition,
removal, redistribution, and retained ownership.

## Schedule bounded passes under shard ownership

Use the owned Fitz shard as the scheduling boundary and keep tenant and processor identities as
the progress and replay boundaries. Qualify a bounded ready queue with scoped passes before
replacing the callback-per-workload runtime. Preserve the provider checkpoint and journal fences
and qualify fairness, failure isolation, and recovery before pruning admission mechanisms.
[Bounded shard design and acceptance gates](workload-execution-design.md#bounded-shard-scheduling)

## Aggregates stay bounded; snapshots are not supported

Portia intentionally has no aggregate snapshot contract and none is planned. Aggregates should
model bounded consistency boundaries that can rehydrate directly from their event streams. A
growing stream is a signal to inspect what that identity owns. Snapshots can reduce replay work,
while the shared stream and its write contention still couple the same decisions. Review which
rules truly need one commit and how the owning lifecycle bounds the facts and state. [Model the decision](aggregates.md#model-the-decision)

Event-store appends are atomic for one aggregate stream. Cross-aggregate workflows use events and
reactors with at-least-once replay safety; Portia does not add a multi-stream transaction or a
transactional request outbox. Archival cannot renumber a retained suffix because aggregate
hydration requires original contiguous offsets. Where a history no longer represents a bounded
consistency boundary, model an explicit domain rollover to a new aggregate instead.

## Projection stores share one version lifecycle

The projector declares its model version and Portia manages durable preparation, replay,
readiness and fenced activation. Serving reads resolve a compatible active generation.
Choose side-by-side rebuild where the provider can isolate generations and publish
activation atomically. Cassie starts with its explicitly selected in-place strategy.
[Projection versions and rebuilds](projection-versioning-design.md)

## Projection checkpoint evidence is generic and entry evidence is opt-in

Portia can store a source position alongside a committed checkpoint and confirm it on
resume. Applications use `DomainEventPosition.MatchesAsync` where a query needs per-entry
evidence, and interpret the source record in terms of the requested resource. The
application still owns the business decision.
[Source evidence for projections and reads](projection-versioning-design.md#source-evidence-for-projections-and-reads)

## Delivery evidence

The normal test suite covers in-process contracts, public consumers, reflection-disabled JSON,
and Fitz integration through Docker Compose. `Cntryl.Portia.Testing` provides reusable conformance suites
for application persistence and for `IEventStore` itself. A backend or platform scenario that did not run is unverified, never
reported as passing. See [scope](scope.md) for the current support boundary.
