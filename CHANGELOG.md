# Changelog

Notable changes to Portia. Entries call out anything that changes observable behavior for an
application already running on a previous version, including telemetry, since dashboards and
alerts are as breaking to change as an API.

## 0.26.14

- Update Fitz .NET to 4.7.4. SDK send and receive buffers are bounded, full receive buffers recover
  by discarding unread messages from the largest consumers, and schedule selector results stream
  with bounded collection. RPC cleanup and receive recovery are more reliable.

## 0.26.13

- Update Fitz .NET to 4.7.3. When the broker supports filter references, repeated processor reads
  reuse a session-local registration and avoid resending the exclusion list. Older brokers continue
  to use inline filters. [Filtered processor reads](docs/fitz.md#filtered-processor-reads)

## 0.26.12

- Workers try memory reclaim before restricting admission. At critical pressure they continue one
  small pass at a time. A measured emergency reserve pauses new passes while leases keep renewing,
  and fresh readings reopen admission automatically. Worker status and metrics report reclaim,
  headroom, and retained scopes.
- Fitz shares exclusion clauses across processors and bounds replay pages and materialized handler
  batches by bytes. Untagged events, unknown schema versions, and checkpoint evidence retain their
  existing handling.
- Shards bound recent-work hints and release capacity callbacks when their wait ends. The in-memory
  Fitz RPC transport applies backpressure to slow consumers.
- The worker sizing guide covers glibc arena tuning and admission thresholds for small Linux
  containers. [Worker sizing](docs/application-setup.md#size-small-linux-workers)

## 0.26.11

- Worker admission discounts clean, reclaimable cgroup file cache, including active file cache.
  A reduction to minimum capacity or a pause logs the measured headroom and its reason. Readiness
  reports whether admission is paused.
- Bootstrap readiness includes elapsed seconds for the current stage. Wall-clock adjustments no
  longer hide stalls. Versioned projection failures distinguish preparation from activation, and
  processors parked behind a dependency report the dispatch wait.
- Startup notification watches retire with departing tenants. Fatal subscription errors stop the
  worker and release queued or granted admission capacity. Shutdown joins peer cleanup and preserves
  independent pass, cancellation, and logging failures.
- Generated HTTP routes report an event-stream concurrency failure as
  `urn:portia:problem:concurrent-change`. Application conflicts retain their existing problem type.
- Cancellation after a Fitz commit request can carry an inner `EventStreamCommitUnknownException`.
  An MCP server deadline reports that uncertainty so the caller can reconcile before retrying.
- A cleanup failure after successful direct schedule dispatch preserves the completion outcome and
  leaves the shared operations budget available to other work.

## 0.26.10

- Work that runs longer than `PortiaWorkerOptions.StallThreshold` gives its worker slot and dependency
  capacity back and keeps running, so work it waits for on the same worker can start. Such work no
  longer counts toward `MaxConcurrentPasses`. Limit slow work inside the handler if many can be slow
  together. [Slow and waiting processors](docs/operations.md#slow-and-waiting-processors)
- A stalled projector counts against the declared database pool through batch disposal. If other
  projectors cannot get a connection for a whole threshold, the worker requests rollback of the oldest
  eligible batch. A clean rollback retries with a longer allowance outside the failure budget.
  Uncertain commits and cleanup errors follow normal failure handling.
- A scheduled firing waits for its turn on a full worker until two seconds after `StallThreshold`.
  Sustained host pressure skips it immediately, and stale memory samples let schedules use the one-slot
  recovery limit. Hosted Fitz listeners skip new direct firings when their direct buffer is full so
  queue handoffs can continue.
- Schema preparation, a saturated store, a long scan or a stuck cleanup no longer holds up unrelated
  workloads. Shards that fail right after each lease grant back off to 30 seconds.
- A timeout alone no longer lowers worker capacity. The failure count restarts when a processor fails at
  a later position. Memory pauses end when no remaining work could free memory.
- Readiness data names up to five outstanding bootstraps, including those waiting for a first turn.
  New log events: 2006 repeated bootstrap attempts, 2007 slow bootstrap, 2008 slow processor and 2009
  requested projector rollback to free a connection.
- Workload intervals longer than about 49 days are rejected at registration.

## 0.26.9

- Core projects using `PortiaCommandBoundaries` now get two warnings for
  `CommitOnSuccess`. `PORTIA224` points to both calls when a command can save twice
  on one path. `PORTIA225` points to a loop that can repeat a successful save.
  A direct success check lets the analyzer distinguish a fallback after refusal
  from a second save after success. Projects that treat warnings as errors can
  configure each rule separately during adoption.
  [Rule scope and adoption](docs/project-structure.md#command-and-stream-boundaries)

## 0.26.8

- Fitz and Cassie test fixtures refresh `:latest` on the first start and reuse that image ID
  for the rest of the fixture. Each test keeps its own broker or database. Fixture-owned Fitz
  brokers check readiness more often and drain for one second so a restart can release the
  storage lease before Docker stops the container.
- In-memory event reads capture the history at the start of the read and create cursors as
  the caller consumes events. Short processor passes avoid copying the remaining history.
  Processor drains, event assertions and storage fakes also allocate less.
- Test waits sample fleet ownership once per pending workload and include the sample time
  in timeout diagnostics. Each poll still checks progress against the captured target.
- Named Fitz fleets now accept `Fitz:ShardCount` and `Fitz:ReconciliationInterval` through
  configuration. The defaults remain 256 shards and one second. Use the same settings on
  every host in an [isolated test fleet](docs/testing.md).
- Cassie checks schema ownership immediately after creating the tracking table. A fresh
  database avoids a 100 ms wait. Other hosts still wait for the committed schema version.

## 0.26.7

- An opted-in command may request one aggregate save per execution. `PORTIA218` now reports an
  error for two saves on a supported execution path, including writes to the same stream.
  `PORTIA223` reports an error when a loop can repeat a save. Mutually exclusive branches and
  switch arms can each save once.
- `PORTIA221` flags a command handler dispatching another command. `PORTIA222` flags an ignored
  command or aggregate execution result. [Rule scope](docs/project-structure.md#command-and-stream-boundaries)

## 0.26.6

- Opt in to `PortiaCommandBoundaries` alongside `PortiaProjectStructure` to detect multiple commit
  requests on a command path (`PORTIA218`), commit requests against another feature's aggregate
  (`PORTIA219`), and direct event appends or unary replay (`PORTIA220`). Advisory reads and dispatch
  through the owning feature's commands remain supported. [Rule scope](docs/project-structure.md#command-and-stream-boundaries)
- Portia's skills and recipes now describe scheduled reconciliation with bounded due-work scans,
  queued owner commands, and recovery under stable child operation identities.
  [Scheduled fan-out](docs/agent-recipes.md#fan-out-scheduled-commands)

## 0.26.5

- **Some Fitz checkpoints saved by 0.26.4 or earlier do not resume.** Fitz stores now need the identity of
  the last event with every checkpoint. Without it, the processor stops at the `Reading` stage on each
  attempt, reports that the source record is missing, and handles no events. Check these before you upgrade:
  - **What is affected.** Fitz projectors and reactors that handle every registered event type, read a single
    stream, use a custom event serializer, or used a broker without stream filtering. Also any whose
    checkpoint was last saved before 0.26.0. Other checkpoints resume as before. Cassie stores are not
    affected.
  - **Projectors.** Clear the model and its checkpoint, and let the projector rebuild from retained history.
  - **Reactors.** Saving `ProjectionCheckpoint.Start` with `FitzKvCheckpointStore` replays the whole history.
    Every effect runs again with the same effect ID, so make sure that repeats are recognized first.
  - **Code that commits to a `FitzKvProjectionStore` itself.** Stage the last event through
    `IProjectionSourceStore` in the same batch. [Filtered processor reads](docs/fitz.md#filtered-processor-reads)
- **A batch reactor retries its whole page after a failure.** Groups that already succeeded in that page run
  again with the same effect IDs. Reactors that handle one event at a time still keep what succeeded.
- **A stream behavior can enumerate its continuation once.** A second enumeration throws
  `InvalidOperationException`. A nested request no longer affects the continuation of the request that sent it.
- Processor lag is measured to the last event that the saved checkpoint covers, even if the processor does
  not handle that event.
- **RPC handlers of the same request type can now overlap.** A worker process runs up to 16 calls of each
  callable request type together. Before, it ran one, so a slow call held up every other caller of that
  type. To keep one call at a time, use `UseRpcConcurrency(1)`. Check these before you upgrade:
  - **Shared singletons.** Those used by RPC handlers must be safe to share between calls.
  - **Handlers that send RPC calls.** With more than three such request types in a process, nested calls can
    use every place on the connection and time out. Choose a lower limit.
    [Handlers that send RPC calls](docs/fitz.md#handlers-that-send-rpc-calls)
  - **Callers that retry.** Stopping a worker ends all its running calls with an unknown outcome. There can
    now be up to 16 for each request type. [Stopping a worker](docs/fitz.md#stopping-a-worker)
  - **`AsyncHandlerOptions.MaxConcurrency` on the Fitz client.** If you set it, one slow request type can now
    use that whole total and hold up the others.
- `UseRpcConcurrency` sets the limit for an application, and the `FitzRpcRequestServer` constructor accepts
  `maxConcurrency`. [RPC concurrency](docs/fitz.md#rpc-concurrency)
- **An API process opens a second Fitz connection after it first writes events.** Fitz serves one
  connection's requests in order, so reads waited behind event commits. Event writes now have their own
  connection in any process that does not coordinate a fleet. A fleet worker keeps the two connections it
  has, and an application that supplies its own `FitzClient` keeps that one. If the broker refuses the extra
  connection, writes continue on the first one. [Connections](docs/fitz.md#connections)
- **Each event starts one processor pass instead of two.** A worker woke every processor a second time for
  a commit that it had just handled, and that pass found nothing. For 16 reactors and events that none of
  them handles, broker requests fell from 14 to 10 for each reactor and event, and broker CPU by about a
  quarter. A chart that counts passes or checkpoint reads will drop.
- **The projectors of a stopping shard share ten seconds for their last saves.** Each one can wait up to two
  seconds to save its place past unrelated events. They wait one after another, so a shard with many
  projectors on a busy worker could exceed `PartitionStopTimeout`, which stops the whole worker. When the
  ten seconds are used up, the remaining projectors stop without saving, and the next owner reads those
  events again. Projectors that a shard drops while it keeps running, such as those of a removed tenant,
  share ten seconds in the same way. If you lower `PartitionStopTimeout`, keep it well above twelve seconds:
  a save that is already running when the stop arrives can add two.
- **Fitz stores report a conflict when another worker saves progress during a resume.** They used to report
  that the checkpoint's source record was missing, and a projector's message advised a rebuild. The worker
  retries as before. The status reason and the log's exception type are now `ProjectionConcurrencyException`
  instead of `InvalidOperationException`.

## 0.26.4

- **A projector can reach the source tail before its durable checkpoint does.** A pass that finds
  only unrelated events usually opens no write transaction. The worker saves the skipped position
  with the next matching batch, after 4,096 skips, or on cooperative handoff. A crash or lost lease
  can replay those skips. If readers require a durable checkpoint after every pass, set
  `ProjectionRunOptions.CheckpointSkippedEvents = true` when registering the projector.
  [Projector progress](docs/projectors-and-reactors.md)
- Versioned projectors can use Fitz filtering during replay. A filtered range separates contiguous
  handler groups. The groups share one transaction, and the new version becomes readable only after
  its checkpoint reaches the captured target. [Filtered processor reads](docs/fitz.md#filtered-processor-reads)
- Update Fitz .NET to 4.7.2. Each lease acquisition has a new owner. After a failed release, the
  same client must wait for the old grant to expire before it can run the work again. Portia
  removes the extra acquisition and release on retry. [Fitz .NET changes](https://github.com/cntryl/fitz-dotnet/blob/v4.7.2/CHANGELOG.md)
- Update the AWS SDK packages for Key Management Service, S3, Secrets Manager, and Simple Email
  Service v2.

## 0.26.3

- `UseReactorProcessing` sets the batch and pass limits for every reactor that does not choose its own.
  Call it before registering reactors. [Reactions](docs/projectors-and-reactors.md#reactions)
- After a Fitz restart, a cold start or a large shard move, processors with new events run before idle
  ones. With 100,000 processors, the slowest new event reached its processor in about 6 seconds instead
  of 13. [Restart Fitz under a loaded fleet](docs/performance-and-scaling.md#restart-fitz-under-a-loaded-fleet)

## 0.26.2

- **Change any partition coordinator you wrote yourself.** `IWorkloadPartitionCoordinator.RunPartitionsAsync`
  passes a `WorkloadOwnership` instead of a cancellation token. Cancel `Stopping` where you cancelled
  the token, and cancel `Lost` as well when ownership ends without a release.
  [Workload coordination](docs/application-setup.md#workload-coordination)
- Fitz registers `IWorkloadPartitionCoordinator` only. Resolving `IWorkloadCoordinator` no longer
  returns its coordinator.
- `FleetRunOptions.ShareAdmissionHints` is removed. Each worker adapts its own concurrency, and fleet
  coordination uses leases only.
- A reactor that handles one event at a time keeps its progress when a later event in the batch fails
  or the worker is asked to stop. It continues from that event instead of repeating the batch. A crash
  or a lost shard lease still repeats it with the same effect IDs. [Recovery](docs/operations.md)
- **A stop that times out is now an error.** `PortiaWorkerDrain.DrainAsync` could report success while
  work was still running after `PartitionStopTimeout`. Work that ignores a lost shard lease now has the
  same limit, and exceeding it stops the worker.
- A worker that is stopping leaves the fleet first, so its slowest shard no longer keeps other workers
  from taking the rest. When a worker joins, one slow shard no longer holds up the others either.
- A worker that keeps restarting no longer blocks takeover for the whole fleet. It waits longer each
  time before it is given work. While one keeps failing, a worker with a new ID can wait up to four
  settle periods, about 8 seconds by default. Set a stable `WorkerId` so the wait applies to the worker
  that is failing.
- Setting the system clock back no longer stops polling, admission recovery, or notification retries.

## 0.26.1

- **With operations enabled, stop every 0.26.0 worker before starting this version.** If a 0.26.0
  worker takes over a reactor batch that a 0.26.1 worker left unfinished, it blocks that reactor until
  an operator repairs it. A 0.26.1 worker can take over from a 0.26.0 worker.
- Journaled single-event reactors commit one attempt per batch instead of one per event, up to
  `MaxBatchSize` (512 by default). Lower it for reactors that make slow calls, because a batch holds
  its worker slot until it finishes. When an event fails inside a batch, the batch's events are
  handled again one at a time with the same effect IDs. A block or repair plan then names only the
  event that failed. [Projectors and reactors](docs/projectors-and-reactors.md)
- Journaled attempts no longer copy the application topology. Each copy grew with the number of
  registered requests, and a large application could run its workers out of memory.
  `OperationalAttempt.Topology` is removed. Attempts already stored keep their copy until retention
  removes them.
- A failed attempt expires once a later attempt commits its last event, even when that attempt also
  picked up newer events.
- Idle shard dispatchers wait until their next deadline instead of spinning just before it, which cut
  idle allocation on large fleets.
- Each projector or reactor batch that has events creates one `portia.processor.batch {Processor}`
  span. It is the parent of the work its handler starts and links to the traces that recorded its
  events. Work a handler starts used to begin its own trace, so trace queries and sampling that relied
  on that change. Idle passes still create no spans. [Processor batches](docs/observability.md#processor-batches)
- Add journal write duration and record size, and gauges for the worker's admission target, maximum,
  and memory pause. `portia.admission.queue.duration` gains a `portia.dependency` dimension and
  second-scale buckets, and aggregate spans report their event count.
  [Instruments](docs/observability.md#instruments)
- Update Fitz .NET to 4.7.0. If you subscribe to `Cntryl.Fitz`, expect many more spans. The client now
  creates one for every operation, so even an idle worker produces several a second, each in its own
  trace. Sample root traces on workers, or add only the meter. Span names, `error.type`, and
  `messaging.destination.name` also change. [Trace contract](docs/observability.md#trace-contract-and-budget)
- Update Cassie .NET to 0.6.0. It sends trace context to the server by default. Set
  `Trace Context=false` in the connection string to turn that off. Pooled opens and closes no longer
  create spans, connection work is no longer counted in `db.client.operation.duration`, and batch spans
  are named for their operations. [Diagnostics](docs/cassie-projections.md#diagnostics-and-connection-options)
- `RequestDelivery`, `RequestDispatch`, its outcome types, and the `ToDelivery` methods are internal.
  Custom queue and notification transports implement `IRequestQueueConsumer` or
  `IRequestNotificationConsumer`.

## 0.26.0

- Retire analyzer warning `PORTIA104`. Typed transient faults, cancellation, and unknown commit
  outcomes keep their distinct [request failure behavior](docs/request-pipeline.md).

- Generated single-event reactors with standalone checkpoints save once per successful bounded
  batch. Handling remains ordered. On failure, retry starts at the prior checkpoint and reuses
  the same effect IDs. Journaled single-event attempts retain one event per attempt.
- Fitz workers schedule bounded passes beneath existing shard leases. Custom partition
  coordinators can register `IWorkloadPartitionCoordinator` and provide lazy membership snapshots.
  [Workload coordination](docs/application-setup.md#workload-coordination)

- Fitz filters known unrelated event versions for generated reactors and projectors on supported
  streams. Processors commit evidence for skipped progress alongside the existing cursor encoding.
  Older and untagged events remain readable. [Filtered processor reads](docs/fitz.md#filtered-processor-reads)
- Compose Portia's OpenAPI operation, schema, and security metadata in named ASP.NET Core
  documents. Declare names for Portia's cached JSON and YAML routes and export each document
  by name. [Named OpenAPI documents](docs/http.md#split-an-api-into-named-documents)
- During event and queued-request schema rollouts, pause old processors at newer event versions,
  release newer queued request contracts for compatible workers, and drain worker ownership before
  resuming from committed progress.
- Fence shared Cassie schema preparation across worker replicas and rebuild missing framework
  metadata under a new preparation fence.
- Map classified transient database failures to `Unavailable` in unary request dispatch. Add
  caught-up advisory projection reads and exact committed stream assertions for application tests.
- Register one scoped projection store for several application ports while preserving provider
  factories and existing application overrides.
- Settle Accounts withdrawals through bounded ledger histories. Expose and reconcile unresolved
  postings, with an optional proven period hint that skips sealed history for new requests.

## 0.24.10

- Run Fitz, Cassie, and Sqrzl test and qualification workflows from `:latest` instead of
  digest-pinned images, so provider regressions fail CI.
- Retry network-style exceptions thrown by startup dependency checks. Application initialization
  failures remain permanent so configuration and setup errors fail fast.
- Keep disconnected Fitz clients temporarily unavailable during startup readiness; authentication
  failures remain permanent.
- Pause critical-memory admission from measured cgroup headroom and recover through a hysteresis
  band, so pressure-sample flapping cannot immediately resume capacity.
- Size automatic worker admission from cgroup CPU quota and throttling plus memory headroom,
  not the host's full visible processor count.
- Apply the same effective cgroup CPU count to tenant, single-process, and Fitz sharded startup
  ceilings, so a half-CPU container does not fan out from its host processor count.
- Defer reconnect and wakeup passes when worker admission is full instead of retaining an
  unbounded queue of callers.
- Keep shard removal, provider-owned startup timeouts, and Fitz reconnect recovery bounded and
  retryable under resource and membership churn.

## 0.24.9

- Add opt-in queue handoff for single-recipient Fitz schedules. The worker validates the firing,
  waits for queue capacity, and preserves already received work when its live subscription
  reconnects. Schedule completion means confirmed queue acceptance. Fitz can still miss firings
  before receipt. Upgrade schedule workers before enabling the option on shared schedules.
  [Schedule queue handoff](docs/fitz.md#hand-off-single-schedule-firings-to-a-queue)
- Keep shared Fitz wakeups running after unrelated commits, so a later matching commit can wake
  the original waiter.
- Let catch-up passes yield after a confirmed batch when peers are waiting. Pause new worker
  admission at critical memory pressure and resume as headroom returns. Fitz reuses journal facts
  when the durable revision and owner still match, preserving checkpoint fencing and retained
  evidence.
- Show admission waits, the current operation, permit ownership, and last confirmed batch in
  processor status. Use `PortiaWorkerOptions.StallThreshold` to configure long-running operation
  reporting. In-process fence timeouts now report the local wait when it is available.
  [Processor operations](docs/operations.md)
- Document fleet readiness, checkpoint progress, and crash recovery. Verify that a replacement
  owner replays the interrupted source set and preserves reactor effects across a crash.
- Update the AWS SDK packages, JsonSchema.Net, and Model Context Protocol. Keep the Roslyn
  compiler, workspaces, and features on their matching release while updating the analyzer rules.
- Update OpenTelemetry across the framework tests and Accounts sample, including the sample's
  Collector image.

## 0.24.8

- Adapt workload admission to host CPU and memory pressure. Processor status now reports admission,
  bootstrap, handoff, and schedule progress so operators can distinguish pending work from a failed
  worker. Yield between consecutive synchronous catch-up passes so other workloads can start.
- Settle Fitz membership before placement and voluntary transfers. Preserve grants during short
  pauses within the lease term; after confirmed session loss, cancel the old callback and resume
  only after a fresh grant. Cap ownership-acquisition retry delays at five seconds.
- Keep Fitz's `FITZ_KV_IDLE_TRANSACTION_TTL_SECS` below Portia's `PartitionStopTimeout`. The updated
  Fitz server default is 20 seconds; deployments with earlier Fitz builds should set it explicitly
  to `20`.
- Qualify constrained fleets at 3, 6, and 9 workers, including grant stability under load and
  recovery after worker loss.

## 0.24.7

- Enable `OperationalOptions.RequireDifferentRepairApprover` to require a second actor to approve
  a repair plan. Plans record the subject and issuer of the actor who previewed them.
  [Processor recovery](docs/operations.md#diagnose-and-recover)
- Use `InMemoryOperationalStore` from `Cntryl.Portia.Testing` to exercise workload blocking,
  repair, and checkpoint commits in process.
- Fall back to the independent Fitz status reader when a status request reaches a worker that has
  released the workload. The reader applies its own authorization using the caller's credentials.
- Store Fitz journal evidence and scope registrations as immutable facts within frame limits.
  Applications can configure `IncidentEvidenceRetention` to release incident details on resolution
  or expiry. The journal and scope index reject unversioned values.
  [Processor operations](docs/operations.md#what-commits-and-what-can-repeat)

## 0.24.6

- Opt in to durable operational block and clearance notifications for exact scopes.
  Fitz commits notices with the journal and retries unacknowledged callbacks in target order.
  Authorized inspection exposes notification health and safe failure details.
  [Processor operations](docs/operations.md#when-a-processor-fails)
- Retry confirmed Cassie schema statement conflicts after rollback while preparing projections.
  [Versioned rebuilds](docs/projection-rebuild-design.md)
- Reduce repeated compiler analyzer work and qualify packed Accounts builds.
  [Accounts Core edit build loop](example/README.md)

## 0.24.5

- Start worker dependency budgets at four passes and adapt to confirmed provider pressure.
  Fitz shares advisory starting targets by default. Cassie prepares one schema at a time per
  database instance. Wakeups can promote initial polls, and expected Fitz lease competition
  logs at Debug without incrementing runner failures. Inspect `Execution.Admission` in
  [processor status](docs/workload-execution-design.md#dependency-admission).
- Declare additional shared providers through `WorkloadOptions.Dependencies`. Set
  `FleetRunOptions.ShareAdmissionHints` to `false` to keep admission local. See
  [connection budgeting](docs/application-setup.md#budget-connections).
- Update the AWS SDK packages for KMS, S3, Secrets Manager and SES, and update JsonSchema.Net
  to 9.7.2.

## 0.24.4

- Resolve aggregate collaborator ownership per feature during builds and document edits.
  Reuse repeated static member bindings and defer hydration entry discovery until
  whole-compilation diagnostics need it. [Project structure](docs/project-structure.md)

## 0.24.3

- Recover versioned Cassie projections when independent workers prepare tables in the same
  schema. Retry confirmed serialization rollbacks within a bounded budget and preserve each
  projection's ownership, preparation receipt, and checkpoint.
  [Versioned rebuilds](docs/projection-rebuild-design.md#what-commits-and-what-callers-see)

## 0.24.2

- Compose a feature's declared request roles with `AddRequestGroup<TGroup>()`. Hosts select each
  group and its transport exposure. Portia checks the full selection for registration conflicts
  before adding services. Accounts selects its balance directory separately.
  [Application composition](docs/application-setup.md#select-application-components)
- Stamp execution attribution before `Apply` when an aggregate raises a fact through
  `IAggregateExecutor`. The default metadata factory uses the configured clock. The writer persists
  the same metadata for replay. Recompile applications that construct `AggregateExecutor` directly
  to bind its updated constructor.
  [Aggregate execution](docs/aggregates.md#execute-a-decision)
- Return retryable `Unavailable` when a Cassie SQL join depends on a projection version that is
  rebuilding or superseded. Declare the other stores with `dependsOn` on `ReadVersionedAsync`.
  [Cassie projections](docs/cassie-projections.md)
- Release Cassie sessions when disposable test databases are cleaned up. The fixture supplies
  unpooled connections for both database creation paths.
  [Provider fixtures](docs/parallel-integration-testing.md#repository-tests)
- Renew Fitz fleet leases through bounded partition cleanup and worker shutdown. If a lease is
  lost, cancel its work immediately.
  [Workload execution](docs/workload-execution-design.md)
- Refresh NuGet dependencies and require .NET SDK 11.0.101. `Portia.Jwt` requires the patched
  `Microsoft.Bcl.Cryptography` 11.0.1. [Security advisory](https://github.com/advisories/GHSA-jhxf-6qff-p2jg)

## 0.24.1

- Apply Common value and event catalog exemptions and query and command checks in nested feature
  folders. Trace hydration from the query or reactor entry point so command-only advisory reads stay
  valid. Keep existing discriminator names when a feature moves.
- Recognize aggregate collaborators through entities and helper chains. Use a feature's
  `Rules/` for shared decisions, `Settings/` for configuration, and `Serialization/`
  for application codecs, JSON converters and options. Put shared application authorization
  policies with the feature's authorizers in `Authorization/`. [Project structure](docs/project-structure.md)
- Retire PORTIA109, PORTIA110, and PORTIA111. Reactor ordering follows business dependencies.
  Reactors can own explicitly replayable external effects. [Reactor replay](docs/design-decisions.md#reactors-model-effects-not-only-commands)

## 0.24.0

### Added

- Seed a projector or reactor scenario with committed records via `GivenRecords`. Scenarios
  preserve event metadata and stream addresses and reject records outside the bound source. Drain
  a single registered processor and tenant through its saved checkpoint with
  `ApplicationFixture.RunProcessorUntilIdleAsync<TProcessor>()`. Both fixture drains work with
  the application's configured event store. [Testing](docs/testing.md)
- Declare minimum-only or maximum-only `DecimalStringRange` bounds. OpenAPI and MCP preserve
  the exact decimal text and describe the supplied endpoint.
  [Contract attributes](docs/contract-attributes.md#exact-decimal-strings)
- Use `PageRequest` and `Page<T>` for forward paging over HTTP and MCP. Cassie maps its keyset
  pages into the shared response. `SnapshotPaging` pages a bounded in-memory snapshot.
  [Forward paging](docs/http.md#forward-paging)

### Changed

- Select request handlers, authorizers, guards, and behaviors from feature extensions, generic helpers, and
  method groups. Enable the generator in the declaring assembly and rebuild component libraries
  with the new packages. Assemblies with no request components skip the request initializer.
  In NativeAOT, the initializer retains the declaring assembly's request components and public
  constructors. [Application composition](docs/application-setup.md#select-application-components)
- Register projectors with `AddProjector<TProjector, TWritePort>(identity)` and one unkeyed
  `AddScoped<TWritePort, TAdapter>()` binding. This replaces `AddProjector<TProjector>(name, source)`,
  `AddProjectionStore`, and `AddCassieProjectionStore`. Move manual generations from
  `ProjectionRunOptions.RebuildId` to the `CheckpointIdentity` constructor. Move automatic
  versions from `ProjectionRunOptions.Version` to `CheckpointIdentity.ForVersion`. Reuse the
  component name, source pattern, and generation to keep existing rows and progress.
  [Projector composition](docs/projectors-and-reactors.md#projector-port-and-store-adapter)
- Adapter hosting extensions register concrete repositories and provider-local services.
  Shared Host setup selects application port bindings and supplies the identity to Core.
  `PORTIA204` allows provider helpers next to adapter repositories, and `PORTIA217` flags direct
  application port bindings and checkpoint identity creation in adapter composition.
  [Project structure](docs/project-structure.md)
- Replace `CassieProjectionVersion` and `ICassieVersionedProjectionStore` with a schema
  version declared by the adapter and the same bound identity supplied to the worker and reader.
  Keep the preparation callback on the adapter. For unversioned Cassie, pair
  `AddCassieSchema` with `RequireCassieSchema(name)` for each required schema.
  [Cassie composition](docs/cassie-projections.md#composition)
- Remove MCP `.ReadOnly()` declarations. Implement `IReadOnlyRequest` on the query contract
  to derive its MCP hint. Host exposure and tool visibility remain explicit.
  [MCP tools](docs/mcp.md#declare-tools-with-the-application)

### Fixed

- Reject a worker's read-only Cassie write binding at startup while allowing read-only hosts
  to observe committed checkpoints. [Cassie composition](docs/cassie-projections.md#composition)
- Complete activation for an empty versioned projection during a fixture drain, even after
  other processors have consumed the event budget. [Testing](docs/testing.md)

## 0.23.0

### Added

- Use `RequestPermissionCheck.ForRecord` to authorize a request at the scope stored on the
  record. Portia evaluates all selected fixed checks first, reads the scope once, and validates
  the kind against every selected record check before evaluating those checks. OpenAPI and the
  request catalog publish the allowed kinds. [HTTP authorization](docs/http.md)
- In-memory projection repositories can stage writes and read batch-local state. Committing
  applies the staged writes with the checkpoint. A failed batch rolls back attempted writes and
  leaves its checkpoint available for replay. [Projector tests](docs/testing.md#projectors)

### Changed

- Replace Portia-namespaced OpenAPI extensions with standard keywords or neutral metadata:
  required non-whitespace strings use `pattern`, faithful numeric ranges use
  `minimum`/`maximum`/`exclusiveMinimum`/`exclusiveMaximum`, string maximums use `maxLength`, and
  typed PUT cases rely on the existing opt-in `x-authorization`. Only metadata that JSON Schema
  cannot express remains as `x-range`, `x-dotnet-pattern`, or `x-utf16-minLength`.
  [Contract attributes](docs/contract-attributes.md#portable-schemas)
- Return `RequestPermissionScope` from `IRequestPermissionAuthorizer.ResolveScopeAsync`.
  A null kind requests the stored scope. Implement `IScopedPermissionEvaluator` with the
  permission name and the validated scope. [HTTP authorization](docs/http.md)
- Select request handlers, authorizers, and guards from feature extensions, generic helpers, and
  method groups. Enable the generator in the declaring assembly and rebuild component libraries
  with the new packages. Assemblies with no request components skip the request initializer.
  In NativeAOT, the initializer retains the declaring assembly's request components and public
  constructors. [Application composition](docs/application-setup.md#select-application-components)
- Register typed projectors through provider-neutral `AddProjector<TProjector>(name, source)`.
  Register the scoped application port and store separately with `AddProjectionStore` or
  `AddCassieProjectionStore`. Cassie version declarations are applied from the store registration;
  the same projector registration works with in-memory, relational, Fitz, and Cassie stores.
  [Cassie composition](docs/cassie-projections.md#composition)
- Fail host startup when a typed projector has no projection store registered under its name, and
  reject a second projection store that claims an application port already bound to another projector.
- Fail host startup when a typed projector is also registered as a service, which `AddProjector`
  would otherwise replace, or when no constructor parameter accepts its projection store.
  [Projectors and reactors](docs/projectors-and-reactors.md#projector-port-and-store-adapter)
- Replace `IFreshness<TQuery, TModel>` and `CassieProjectionSnapshot<TRow>` with repository reads
  that return `Result<ProjectionSnapshot<TModel>>`. Pass the read result to
  `ProjectionFreshnessObserver.ObserveAsync`. Repository errors propagate, and inconclusive source
  progress returns unknown freshness with a diagnostic. Accounts uses one checkpoint identity
  for the reader and worker and binds tenant templates before reading.
  [Projection freshness](docs/projectors-and-reactors.md#observe-freshness-for-an-advisory-read)
- Register a typed reactor with `AddReactor<TReactor>(name, source)`. Handler interfaces select
  events and opt into batch processing. Replace `SendReactionAsync` with
  `SendAsync(command, context, ct)`, and derive the same stable replay keys with
  `context.CreateEffectId(effectName)`. Reactors with only single-event handlers checkpoint after
  each event. Batch reactors checkpoint after the bounded batch succeeds.
  [Reactor authoring](docs/projectors-and-reactors.md#reactions)
- Generated JSON binding parses through the configured HTTP body limit using the parser's
  pooled buffer. Optional UTF-8 preambles are accepted, and oversized chunked bodies return 413.
- Write projectors and reactors only as typed handlers. `Projector`, `BatchProjector`, `Reactor`,
  `BatchReactor`, the `WorkloadScope` overloads of `AddProjector` and `AddReactor`, and the public
  `ProjectorRunner` and `ReactorRunner` are removed. Generated dispatch registers a static delegate.
  Projectors always process batches. Run a processor directly with `ProjectorScenario.RunAsync<T>`
  or `ReactorScenario.RunAsync<T>`. `IReactorPrincipalProvider.GetPrincipal` takes the reactor name.
  PORTIA002, PORTIA005, and PORTIA017 are retired.
  [Projectors and reactors](docs/projectors-and-reactors.md)
- Put provider repositories in `{App}.Adapters.{Provider}` projects. PORTIA206 now treats every
  provider and host package, including `Portia.Cassie`, `Portia.Mcp`, `Portia.Jwt`,
  `Portia.OpenTelemetry`, and `Portia.Testing*`, as infrastructure for Common and Core. Adapters
  hold only `Features/{Feature}/Repositories` and register nothing. PORTIA204 also reports
  projectors, reactors, and bootstrap handlers declared in Host or Shared projects.
  [Project structure](docs/project-structure.md)
- PORTIA112 reports a projector, reactor, or handler that depends on a concrete projection store
  instead of an application port. PORTIA100 exempts only projection-contract interfaces, and
  PORTIA110 no longer allows `IProjectionCheckpointStore` by default.
- Rename `CassieProjectionRepository` to `CassieProjectionStore` and
  `ICassieVersionedProjectionRepository` to `ICassieVersionedProjectionStore`. Register versioned
  stores with `AddCassieProjectionStore<TPort, TStore>()`; the single-schema overload is removed.
  [Cassie composition](docs/cassie-projections.md#composition)
- Compose providers through one naming rule. `UseFitzClient` becomes `AddFitz(FitzClient)`,
  `AddAwsSecretsManager(client)` becomes `AddAwsSecrets(builder => builder.UseClient(client))`,
  `AddTwilioSms` requires its configuration, and `IPortiaComponentRegistration` uses
  `AddRequestAuthorizer` and `AddRequestGuard`. Builder extension classes are named
  `{Provider}PortiaBuilderExtensions`. `AddPortiaEvent` and the manual `AddPortia*Runner`
  registrations are internal.

## 0.21.2

### Added

- Typed Cassie projectors can register with the repository's declared version and use typed batch
  reads and upserts inside the projection transaction. Versioned reads can capture the model,
  checkpoint, and source evidence together for advisory freshness checks. The hosted Accounts API
  and Worker exercise this path with Fitz events and Cassie storage.
  [Cassie projection repositories](docs/cassie-projections.md) · [Accounts example](example/README.md)
- `ProjectorScenario` accepts versioned registrations. An in-memory event source can also drive
  native Cassie replay and checkpoint tests without a broker.
  [Testing versioned Cassie projections](docs/testing.md#test-a-versioned-cassie-repository)

### Changed

- Portia enforces declared request permissions through `IScopedPermissionEvaluator`. Permission
  authorizers resolve scope with `ResolveScopeAsync`. Register the evaluator when composing a host
  that uses declared permissions. [HTTP authorization](docs/http.md)
- Typed Cassie table mappings now bind each declared column to its read and write conversions.
  `ReadPageAsync` returns a `Result` with a validation error for a malformed or mismatched cursor.
  [Typed rows and paging](docs/cassie-projections.md)
- Cassie commits source evidence with projection progress and verifies the source record before
  resuming. Older checkpoint table layouts require a fresh projection database and replay from
  retained events. [Cassie projection repositories](docs/cassie-projections.md)

### Fixed

- Decimal sort keys round-trip through Cassie page continuations. A format or JSON decoding error
  during a version cutover returns retryable unavailability when the read's version has been
  superseded. [Versioned projection rebuilds](docs/projection-rebuild-design.md)

## 0.21.1

### Added

- Cassie projection repositories support typed tables with scoped keys, bulk lookups, keyset
  pagination, and optional totals. [Cassie projection repositories](docs/cassie-projections.md)

### Changed

- A Cassie projector version increase rebuilds its owned read-model tables in place from retained
  Fitz events. Queries return retryable unavailable until the new version reaches its replay target.
  Register a parallel projector when two read models need to serve at once.
  [Versioned projection rebuilds](docs/projection-rebuild-design.md)

## 0.21.0

### Added

- `AddLocalReadCache<TKey, TValue>` lets a repository share concurrent reads by key and optionally
  retain successful immutable results for an absolute age. Each host bounds retained values and
  tracked loads and reports cache activity by configured name.
- Accounts can share in-flight projection snapshots and offer conditional HTTP balance reads.
  Each caller verifies the balance against the live event source before receiving `200` or `304`.

### Changed

- The Accounts projector folds contiguous postings in source order and commits one update per touched
  account with the source evidence and checkpoint. Fitz stores balance and history together, and
  PostgreSQL updates sets of accounts using the existing schema. Rebuild a Fitz candidate generation
  from retained history before moving API and MCP readers. [Accounts cutover](example/README.md)
- Fitz replay reuses the cursor's route binding. Empty aggregate replays skip the replay buffer,
  and singleton append validation avoids allocating a duplicate-ID set. Accounts confirms a
  previously committed retry from one validated history and rechecks new postings after admission.

## 0.20.4

### Added

- Cassie projectors can opt into version-triggered rebuilds from Fitz area and realm streams
  with native pattern metadata. Portia prepares an isolated schema supplied by the application,
  fences projection writes, and activates the new generation after replay reaches its recorded
  source position. Queries for that version return a retryable unavailable result during preparation
  and replay.
- `IRequestPermissionAuthorizer<TRequest>` shares application permission names and scope kinds
  between dispatch, the request catalog, and OpenAPI metadata. Declare fixed checks, checks
  selected by a request field, or different checks for each typed PUT case.

### Changed

- Renamed the opt-in OpenAPI extension from `x-portia-authorization` to `x-authorization`.

### Documentation

- The reservation workflow tests and guide show how typed command outcomes settle business
  refusals and resume after an interrupted parent write.
- Added a review recipe for finding event-history folds that duplicate current state owned by
  an aggregate or projector.

## 0.20.3

### Added

- `CreatePortiaRequestCatalog()` exports deterministic JSON for the selected host, including local
  handlers, send-only registrations, transport routes, and mapped HTTP methods and paths. Typed PUT
  cases include their body selector and value.
- Set `IncludeRequestAuthorization` to emit `x-portia-authorization` in OpenAPI JSON and YAML. The
  extension describes declared actor policies, permissions, and application authorizer presence,
  including the declarations for each typed PUT case.
- Composition tests can inspect `McpToolRegistration.Visibility` and `VisibilityPolicyType` without
  activating a policy. `Default` distinguishes an omitted visibility choice.

### Changed

- `PORTIA034` also rejects aggregate and event writers injected into read-only request handlers,
  including `IEventStore`. It flags calls that open or commit a projection write batch. Give read-only
  handlers a reader or a read-only repository interface.

### Fixed

- Generated HTTP handlers return a retryable `503` for transient database exceptions. An unknown
  event-stream commit still returns a distinct `500` problem for reconciliation.
- Typed PUT and `RequiredWhen` accept equivalent instances of the built-in JSON string converter,
  avoiding intermittent endpoint setup failures.

### Documentation

- Added examples for validating host composition without starting providers and using projected
  revisions as expected write versions. Recorded design proposals for version-triggered projection
  rebuilds and reactor command outcomes.

## 0.20.2

### Added

- Portia HTTP and MCP bind before waiting for required infrastructure. Readiness and authorized
  application routes return `503` during startup, while liveness remains reachable. The same
  process admits work when its dependencies recover within the startup budget.
- `RequireDependency<TCheck>(name)`, `RemoveRequiredDependency(name)`, and `PortiaStartupOptions`
  configure scoped checks and provider startup for APIs, workers, and MCP stdio. Fitz and Cassie
  supply defaults. Replacing a check keeps provider setup. Removing the requirement transfers
  setup ownership to the application.

### Changed

- `MapPortiaProbes(readinessPath: "/healthz")` selects the readiness route. The default remains
  `/readyz`. Accounts API and MCP HTTP expose anonymous `/healthz` for load balancers.
- `PortiaStartupOptions` replaces Fitz-specific startup timeouts. Cassie retries its built-in
  metadata initialization on transient failures, then runs application schema callbacks once.
- After startup, readiness rechecks required dependencies alongside ordinary health checks.
  Bootstrap and other worker workloads can run while ordinary readiness checks wait for their outcomes.

## 0.20.1

### Added

- `AddBootstrap` runs scoped startup handlers under fleet ownership. A worker can run a single
  global handler or one per active tenant. Assignments retry eligible transient failures, share the
  worker admission limit, and log terminal failures while other work continues.
- `AddPortiaProbes` and `MapPortiaProbes` expose startup, liveness, and readiness using the same
  checks in API, MCP, and worker hosts. The Accounts example reports readiness after the required
  opening is committed and its projection catches up.
- `PortiaRetry.RunAsync` re-evaluates opted-in operations in fresh scopes after confirmed write
  contention or a transient `Unavailable` failure, with bounded jittered backoff. A scope cleanup
  failure preserves the original operation diagnostic, including an unknown commit.
- `ApplicationFixture` provides in-memory queue publication, notice sends, remote requests, and
  schedule definitions for broker-free tests.
- `IFreshness<TQuery, TModel>` returns a projection model with sampled freshness for advisory reads.
  `ProjectionFreshnessObserver` measures source progress from the checkpoint captured with the model
  and verifies its last applied source event. Accounts demonstrates the capability on Fitz KV and
  PostgreSQL projections.
- Application structure diagnostics recognize the `Host.Api`, `Host.Mcp`, and `Host.Worker` project
  layout. Accounts demonstrates the same `src/` and `test/` structure with the diagnostics enabled.
- Accounts demonstrates one immutable ownership event per account and one posting per transaction.
  The balance projector sums credits and debits, and the withdrawal command uses a fresh balance
  as advisory preflight. The revised example uses a new `ledger` event scope and projection tables.

### Changed

- `PORTIA203` flags files in a feature's `Sources/` folder and directs teams to Core ports,
  host adapters, projection repositories, or the type that owns a private helper.
- Fitz setup registers portable storage and outbound transport defaults by capability. Register
  an application implementation first to replace one. Use `IFitzClientAccessor` inside Fitz-specific
  adapters in place of direct DI registrations for `IKvClient`, `IStreamClient`, and `IScheduleClient`.
  Managed request workers can be enabled by transport.

## 0.20.0

### Added

- Twilio status callbacks can use HTTP on explicitly named hosts through `UseStatusCallbacks` with
  `insecureHttpHosts`. The sender and signature verifier share the validated address.
- `ApplicationFixture` composes a feature with in-memory events and runs commands, queries, and
  streams through its registered request bus with an explicit actor. Assert on the returned result,
  stream, or application state. `RunUntilIdleAsync` drains registered processors for the tenants
  under test. `InMemoryProjectionStore` lets a test repository share the same transaction and
  checkpoint contract as the production projector.
- `Cntryl.Portia.Testing.Fitz` provisions isolated brokers and exposes a ready SDK client through
  `FitzTestFixture.CreateApplicationAsync`. `Cntryl.Portia.Testing.Cassie` provisions databases
  with the application's schema and write policy through `CassieTestFixture.CreateDatabaseAsync`.
  Both compose in-memory events for tests that use a real repository without starting app hosts.
- `ReactorScenario.SentDispatches` records the actor and dispatch context for every outgoing
  request, including logical request, correlation, causation, and execution IDs.
- `CassieTestDatabase.WriteProjectionAsync` seeds read-model rows through a scoped repository
  batch while retaining the current source checkpoint.
- `PortiaXunitFixture.CreateTestAsync` accepts a `TestResources` callback so separate API and worker
  hosts can share providers and settings for one test. Provider handles expose their connection
  information and can restart Fitz or Cassie at the same endpoint. Persistent providers retain data,
  while an in-memory Cassie server starts empty on restart.
- `WaitForProcessorAsync<T>` waits for the selected workload and tenant to process the source tail
  observed at the start of the wait. `PortiaTest.WaitForOutcomeAsync` waits for an observable
  application result when the workflow extends beyond that checkpoint.
- `RelationalProjectionStore` lets a repository use its native ADO.NET connection and transaction for
  read-model writes and conditional checkpoint advancement. The Accounts example includes a
  PostgreSQL implementation.
- `IProjectionCommitEvidence` lets a batch report a committed, rejected, or unconfirmed write.
  `ProcessorFailureException.CommitOutcomeUnknown` exposes uncertainty to callers inspecting a
  failed processor pass. `IProjectionSourceStore` lets a repository commit the source event identity
  with its checkpoint and verify that record before resuming. Fitz implements the exact-offset lookup
  through `IDomainEventReader.ReadRecordAsync`.
- `FitzKvProjectionStore` adds helpers for scoped reads, reading progress in a projection snapshot,
  and reading or writing values in the active projection batch.
- `RequestError.Unavailable` reports a retryable dependency outage. The new
  `RequestErrorKind.Unavailable` maps to HTTP `503` and the telemetry label `unavailable`.
  Generated OpenAPI documents advertise `503`, and exhaustive switches over `RequestErrorKind`
  need a new arm.

### Changed

- Use `Cntryl.Portia.Testing.Mcp` for MCP client tests, `Cntryl.Portia.Operations.AspNetCore`
  for operator endpoints, and `Cntryl.Portia.OpenTelemetry` for the OpenTelemetry integration.
  Replace `Cntryl.Portia.Mcp.Testing`, `Cntryl.Portia.Admin.Mcp.AspNetCore`, and
  `Cntryl.Portia.Telemetry`, respectively, in direct package references. The assemblies, projects,
  and directories use the new names as well.
- Register typed projectors with `AddProjector<TProjector, TStore>` and a factory. Portia resolves
  one scoped store for the handler and runner. The store owns the write batch and checkpoint, and
  application handlers can depend on their own write interface.
- Run `ProjectorScenario.RunAsync<T>` and `ReactorScenario.RunAsync<T>` with the application's
  registration callback and a fresh seeded history. Bind an explicit tenant for tenant workloads.
  Projector handlers and their injected readers see the same history. Reactor scenarios record
  outgoing requests in `SentRequests`. Use `ApplicationFixture` for successive committed updates
  or a workflow that must execute the receiving handlers.
- Hosted test providers are opt-in. Register `FitzTestFixture` or `CassieTestFixture` alongside
  `PortiaXunitFixture` and configure resources for each test. Dispose and restart a host independently
  of the providers it shares with the other hosts.
- `MapPortia*` explicitly opts unary and streaming requests into HTTP, including requests that
  lack `ICallable`. `ICallable` continues to gate RPC, queues, and MCP.
- `CassieProjectionRepository.CreateCommand` and `CassieProjectionReadSession.CreateCommand`
  return ADO.NET `DbCommand` with the active transaction.
- Update `ModelContextProtocol` and `ModelContextProtocol.AspNetCore` to `2.4.1`.
- Split Accounts into Core and Infrastructure alongside the API and worker. The example has separate
  unit, provider integration, and functional test projects. CI runs the storage and hosted API and
  worker suites and uses the renamed test and compiler benchmark projects.

### Fixed

- Reject repeated typed projector registrations that change the store type or resolver. Fitz
  invalidates borrowed transactions when their batch finishes. Portia owns commit, rollback, and
  disposal.
- PORTIA100 recognizes direct ADO.NET data sources and Fitz KV clients among projector effect
  dependencies, including inherited or implemented dependency types. The application boundary
  analyzer recognizes the renamed Operations ASP.NET Core assembly.
- Generated HTTP responses distinguish an unknown event-stream commit with problem type
  `urn:portia:problem:commit-outcome-unknown`. MCP tools return `CommitOutcomeUnknown` in
  `portia/error` metadata. Reconcile the original business operation before repeating it.
- Accounts verifies the requested account's opening and latest events and checks that account's
  stream tail. Its balance stays available while another account's projection is behind. The API
  still reports `503` for the requested account when its balance is behind or its history has
  changed. Replacement projection cutover uses tenant-wide processor progress.
- In-memory projection batches match the runtime store lifetime. Hosted test teardown holds provider
  resources until the application entry point exits, and outcome waits report the last observation
  when they time out.
- Provider tests default to the latest Cassie, Fitz, and Sqrzl images. Compose and CI accept
  `CASSIE_TEST_IMAGE`, `FITZ_TEST_IMAGE`, and `SQRZL_TEST_IMAGE` overrides. The Cassie fixture
  exercises overlapping schema changes in separate databases and retries deferred cleanup within
  its existing timeout.

### Removed

- Remove `RequestScenario`, its request and stream expectation DSL, and the PORTIA107 analyzer.
  Migrate these tests to `ApplicationFixture` and ordinary assertions.
- Remove `StoreFixture`, the public `TestProcessorRunner` and its options and result types,
  and the public scenario entry points that took an already constructed projector or reactor.
  `ProjectorScenario.Store`, `ReactorScenario.Requests`, and
  `ReactorScenario.RunFromCheckpointAsync` are retired. Use registered scenarios or the shared
  application fixture and the application's repository to observe effects.
- Remove `PortiaTestOptions`, `PortiaTestCassie`, `ManagedTestEndpoints`, and provider restart and
  database creation methods on the generic fixture types. Use `TestResources` and the provider
  fixtures and handles.
- Remove `IProjector.Store` and the store-inferred `AddProjector<TProjector>` registration.
  Register a typed store explicitly and pass that store when registering manual dispatch.

### Documentation

- The [application testing guide](docs/testing.md) covers project and package setup, unit,
  integration, and functional boundaries, NSubstitute, replay, and a copy-ready coding-agent prompt.
- Record the settled Fitz queue acceptance and at-least-once reactor replay guarantees, with the
  application responsibilities reviewers should verify.

## 0.19.0

### Upgrade notes

- Pass the registered schema name to `AddCassieProjection` and register its initializer with
  `AddCassieSchema`. See the [before-and-after registration](docs/cassie-projections.md#upgrade-to-0190-from-earlier-releases).
- Cassie projection repositories use the configured server write policy by default. The strict
  projection write policy was removed. Use the replayable policy when the application can rebuild
  from retained events. See the [Cassie projection guide](https://github.com/cntryl/portia/blob/v0.19.0/docs/cassie-projections.md).
- Use the [0.19.0 provider guide](https://github.com/cntryl/portia/blob/v0.19.0/docs/parallel-integration-testing.md)
  for the xUnit fixtures in the published 0.19.0 packages.

## 0.18.2

### Fixed

- Generate directional numeric schemas for OpenAPI and MCP: inputs follow JSON read handling,
  and outputs follow write handling, including nested models and collections.
- Keep numeric examples and schema patterns aligned with serializer behavior, including custom
  resolvers and floating-point values.

## 0.18.1

### Added

- Mark unary and streaming queries with `IReadOnlyRequest`. PORTIA034 rejects handler dependencies
  on `IRequestBus` and `IAggregateExecutor`. PORTIA035 requires the marker for HTTP GET mappings. Use
  `[AllowGetSideEffects]` on a request that intentionally records a side effect through GET.
- `ReactorScenario.RunFromCheckpointAsync` uses the reactor's conditional checkpoint store to
  exercise save failures, redelivery, and resume.

### Fixed

- Generate JSON metadata for supported external DTOs used with `PortiaJsonMetadata.For<T>()`.
- Preserve the original context-bound options in intercepted JSON calls.
- Generate metadata for parameterized constructors with required members.
- Inherit configured JSON number handling in generated metadata, including nested and generic
  integer members in OpenAPI.

### Documentation

- The reactor testing guide shows how to script result-bearing and streaming requests.

## 0.18.0

JSON needs no boilerplate. Portia generates System.Text.Json metadata for every type an application serializes, so
applications declare no `JsonSerializerContext`, no `[JsonSerializable]` list and no JSON registration, and the same
metadata serves JIT and NativeAOT. See [JSON and NativeAOT](docs/native-aot.md).

### Added

- Every record, record struct, enum, Portia contract (requests, results, stream items, `[Discriminator]` types) and
  data-shaped class an assembly declares gets generated metadata, with everything its members reach: nested types,
  arrays, nullable values, closed generics, standard collections and their interfaces, `IAsyncEnumerable<T>`, and
  converter-backed types with their element arrays. Requests an application dispatches and contracts it references
  from assemblies without Portia's generator are described by the referencing assembly.
- Every System.Text.Json attribute is honored, and the metadata behaves as reflection-based System.Text.Json does with
  the same options, down to byte-identical output and identical error messages: names, every ignore condition,
  `required` and `[JsonRequired]`, constructors, public and non-public `[JsonInclude]`, type and member converters
  (factories and nullable members included), polymorphism, property order, number handling, populate, extension data,
  unmapped-member handling, nullable annotations with `[AllowNull]`/`[DisallowNull]`/`[MaybeNull]`/`[NotNull]`,
  constructor defaults, init-only and private setters, fields and structs.
- Reflection-based `JsonSerializer` calls on a type known at compile time (`Serialize`, `Deserialize`, the stream,
  `Utf8JsonWriter`/`Utf8JsonReader` and `IAsyncEnumerable<T>` overloads, `JsonElement.Deserialize<T>()`) and the
  `System.Net.Http.Json` helpers are redirected to generated metadata, keeping each API's defaults; their IL2026 and
  IL3050 warnings are suppressed at exactly those calls.
- Generated fast-path writers: with Portia's contract options, or System.Text.Json's defaults, serialization performs
  and allocates like System.Text.Json's own generated fast path. Other options write from the metadata with the same
  output.
- `PortiaJsonMetadata.For<T>(options)` returns generated metadata for APIs that take a `JsonTypeInfo<T>`, and
  `PortiaJsonMetadata.Resolver` composes generated metadata into an application's own options (for example with
  `WithAddedModifier`).

### Changed

- Portia's contract options are served by one Portia `JsonSerializerContext`, which carries contract facts for
  validation, OpenAPI and MCP. Contract facts are generated once, beside each type's metadata.
- A contracts project of about 4,500 types compiles in about a third of the time it took with source-generated
  contexts, with less than a tenth of the generated code.

### Removed

- `[PortiaJsonContext]`, `PortiaJsonRootAttribute`, `PortiaBuilder.AddGeneratedJsonContext`, `PortiaBuilder.AddGeneratedContractMetadata`, `PORTIA025` (unregistered
  JSON root), `PORTIA030` (unsupported JSON context) and the code fix that added `[JsonSerializable]` entries. Delete
  application JSON contexts that existed for Portia; a `JsonSerializerContext` kept for the application's own options
  still works, and calls that pass it are not intercepted.

## 0.17.4

### Added

- Core can be split into layer projects named `{App}.Core.{Layer}`. They are Core projects without
  setting a role, and may reference other Core projects of the same application. Projects ending in
  `.Tests` or `.Testing` are test projects without `IsTestProject`.
- `PORTIA215` warns when a host references a Core layer with `Hosting/*HostingExtensions` but never
  calls them. `PORTIA216` warns when one feature is declared in two Core projects.
- A feature named after another language's reserved word, such as `Shared`, no longer trips CA1716
  on its feature namespaces.

### Changed

- Outbound email accepts up to 7 MiB of combined attachment content, up from 5 MiB. Base64 makes
  that about 9.8 MB, within Azure Communication Services' default 10 MB request and SES's 40 MB
  message.
- Source generators do much less work on large projects: contract metadata is held once per JSON
  context, unrelated attributes and method bodies are no longer bound, and referenced events are
  discovered per file. The registration interceptor now references the metadata factory emitted
  for each `[PortiaJsonContext]` instead of inlining a second copy of its metadata.

## 0.17.1

- Update the Fitz .NET dependencies to 4.5.1. Pattern progress and tail reads use broker metadata,
  operational state lists batch their KV reads, and sequenced Stream notification gaps trigger full
  reconciliation without relying on polling alone.
- Update the Fitz .NET dependency to 4.5.0, which fixes decoding populated Stream Peek responses.

## 0.17.0

### Added

- Cassie projections support passwords obtained from the host on each physical connection, including
  short-lived AWS IAM credentials. Pass `CassiePasswordProviderOptions` to `AddCassie()` with a
  passwordless connection string. Reusing a pooled session skips the callback.

## 0.15.1

### Added

- Portia now owns `IPublicRequest`, `IAuthenticatedRequest`, and `ISystemRequest`. Register the standard policies
  with `RequireRequestActors()`. Opt in to build-time classification with `PortiaRequireRequestActor`.
  Applications with same-named interfaces should replace their declarations and update authorizer registrations.
- `ActorAttribution.TryFromAuthenticatedPrincipal` resolves one authenticated identity and one unambiguous
  subject/issuer pair. Event attribution rejects conflicting identities or claims.

### Fixed

- A routed `ISystemRequest` without a transport marker no longer generates an invalid callable RPC registration.
  A system request can have either request shape. JSON coverage follows the operations that use serialization.

### Changed

- Retired `PORTIA208` and its aggregate size budget. Applications can remove
  `portia_aggregate_semantic_budget` from their analyzer configuration.
- `PORTIA204` accepts child entity types shared by multiple aggregate types. It flags misplaced
  roots, event contracts, and Portia components in `Aggregates/Entities/` and identifies their
  destination folders.

## 0.15.0

### Added

- Portia Data Protection adds authenticated payload encryption and keyed verification with
  rotating keys. Applications can pin independent keys for identifier indexes.
- The AWS provider stores wrapped roots in Secrets Manager and unwraps them with KMS.
  Local Development hosts can explicitly register a persistent file key ring.
- Portia Secrets adds a shared current-secret reader and an AWS Secrets Manager adapter, which
  also reads the AWS data protection key ring manifest.

## 0.14.11

### Fixed

- `PORTIA213` accepts `Mcp`, `Host`, and `Shared` application project roles.
- Project roles can be configured with `portia_project_role` in `.editorconfig` or
  `PortiaProjectRole` in MSBuild.
- Explicit shared-library roles keep file, namespace, and dependency checks without forcing
  a Common/Core/Api/Worker name.

## 0.17.3

- Update Cntryl.Cassie to 0.4.2 and the Cntryl.Fitz package family to 4.5.3,
  bringing Portia the newly published database and messaging instrumentation updates.

### Added

- MCP tools support `Authenticated()`, `Public()` and `VisibleTo<TPolicy>()`. `tools/list` returns only the tools the caller may see, and `tools/call` on a hidden tool fails exactly like an unknown tool.
- `IMcpVisibilityPolicy` gains `IsVisibleAsync(actor, McpEntryDescriptor, cancellationToken)`, which names the tool, resource or prompt being judged. Resources and prompts use it too.

### Changed

- The actor-only `IMcpVisibilityPolicy.IsVisibleAsync` now has a default implementation that hides the entry, so a policy can implement only the descriptor overload. Existing implementations keep working unchanged.
- Tools with no visibility choice stay visible to every caller their endpoint admits, as before. Choose `Authenticated()` or `VisibleTo<TPolicy>()` to narrow a tool.

## 0.14.10

### Added

- `PORTIA213` accepts `Mcp`, `Host`, and `Shared` project roles, configurable through
  `portia_project_role` in `.editorconfig` or `PortiaProjectRole` in MSBuild.
- Processor status reports attempt history, retry timing, checkpoint observations, ownership evidence, and the next recovery action.
- Operational journal retries report their wait boundaries and preserve ambiguous commit outcomes for reconciliation.

### Changed

- Reactors require checkpoint stores with atomic compare-and-advance, preventing stale writers from replacing newer checkpoints.

### Fixed

- Processor retry budgets include failures during dependency-scope cleanup.
- Status requests retain partial evidence when an owner probe times out or loses ownership.

## 0.14.9

### Added

- Outbound email supports up to eight owned attachments and 5 MiB of combined content. AWS SES and Azure submit attachments with the message.
- Twilio status callbacks can use loopback addresses for local emulators; public callback URLs require HTTPS, and signature verification uses the configured callback URL.
- `PORTIA108` flags aggregate event handlers that contain business validation or expected failure behavior.
- Application structure diagnostics enforce Api/Worker composition boundaries, same-feature entity ownership, and statically bound query/reactor hydration restrictions.

### Fixed

- `PORTIA024` rejects non-ASCII declared route segments before Fitz rejects them at runtime.

## 0.14.8

### Added

- `Aggregate.IsNew` is true when a hydrated aggregate has no committed state events.
- `Created(template, includePayload: false)` can resolve `Location` from a typed result and send an empty HTTP body.
  A replaced PUT returns 200 with a payload or 204 with an empty body.
- `IUnaryRequest` supports dispatch with a plain `Result` from actor and parent contexts, including reactions.
  `ReactorScenario.RespondByDefault<T>` supplies an explicit typed fallback behind exact request scripts.
- `DecimalString` preserves exact decimal values in JSON strings and HTTP text binding. `DecimalStringRange`
  validates exact bounds and publishes them in OpenAPI.
- `RequiredWhen` applies conditional input validation after authorization and describes the condition in OpenAPI.
- `MapPortiaPutByBody` selects one typed request from a JSON body and documents each case and its static permission.
- `WritePortiaOpenApiYamlAsync` exports the configured OpenAPI YAML document before server startup.

### Changed

- **Breaking:** `PortiaCreateOutcome` uses `Kind` with `Created`, `Repeated`, and `Replaced` values. Update callers
  that used `IsCreated` or a boolean constructor. The serialized outcome now carries `kind`.

### Fixed

- Create endpoints publish response metadata for 200 and 201 with the effective payload and `Location` contract.

## 0.14.7

### Added

- Request members can bind from HTTP headers. `AddHttp(http => http.FromHeader<TContract>(x => x.Member, "Name"))`
  binds a contract member on every endpoint whose request implements the contract, with no per-endpoint
  configuration; `FromHeader(x => x.Member, "Name")` on an endpoint binds one. Header members are published as
  OpenAPI header parameters. Credential headers, `Accept`, `Content-Type` and `Prefer` are refused.

### Changed

- **Breaking:** a `FromQuery` member now has exactly one source. On POST, PUT and PATCH, sending its value in the
  JSON or form body returns 400; previously the body copy was ignored. `FromHeader` members follow the same rule.
- **Breaking:** `PortiaEndpointConfigurationBase.IsQueryMember`, used only by generated code, is removed. Generated
  binding now resolves member sources once per mapped endpoint.

## 0.14.6

### Fixed

- Created endpoint responses now document the payload's Portia schema for both 200 and 201. OpenAPI no longer includes
  wrapper fields or a redundant ASP.NET-generated payload schema.

## 0.14.5

### Added

- Create outcomes are available from `Cntryl.Portia.Abstractions`, allowing application request contracts and worker
  hosts to use them without an ASP.NET Core dependency. Created locations can read public payload members after the
  handler returns, after route and request members in precedence order. A payload-less outcome returns 201 or 200 with
  `Location` and no body.

### Changed

- Updated AWS SDK and Cntryl testing convention package pins to their latest stable releases.
- Standardized all project root namespaces on `Cntryl.Portia` and fail builds that override the shared value.

## 0.14.4

### Added

- HTTP routes can opt into `Created(uriTemplate)` with a `PortiaCreateOutcome<T>` handler result.
  A first create returns 201 and a handler-confirmed identical repeat returns 200. Both return
  the same payload shape and a `Location` built from route values and bound request members.
  OpenAPI documents both responses.

## 0.14.3

### Added

- `AddProjector<TProjector>(name, source)` hosts a plain C# projector with typed handlers.
  Its declared repository owns both writes and checkpoints. `ProjectorScenario` can exercise
  the same generated dispatch. Projectors derived from `Projector` use the scope-based overload.

- `AddReactor<THandler, TEvent>(name, source)` hosts an ordinary `IReactorHandler<TEvent>` class.
  The source selects tenant or global scope, and the handler uses the host's reactor checkpoint store.

### Changed

- Fitz projection rebuilds store each candidate in its own resource. Read a candidate with
  `BeginReadAsync(identity, ct)`. Rebuild existing candidates created under the shared-resource layout.
- Portia now uses Fitz 4.3.0 and Cassie 0.2.1. The in-memory Fitz RPC client's streaming overloads
  are named `CallStreamingAsync`.
- Asynchronous HTTP documentation and generated OpenAPI describe the queue acceptance receipt and
  provider-owned crash recovery.

### Fixed

- Fitz confirms an unacknowledged event commit by matching the exact batch at its expected offsets.
  An unresolved commit raises `EventStreamCommitUnknownException` and reports an `unknown`
  event-store outcome.
- A source-read repair stays `running` until processing verifies recovery. An empty successful read
  reports `resumed`. Terminal failure and ownership handoff before read verification both preserve
  the workload block.
- A repair that loses its owner before the retry starts stays blocked. Once an attempt starts,
  a replacement owner replays its original records only while the checkpoint still matches.
- Fleet shutdown applies its deadline to cancellation callbacks, keeps their resources alive until
  they return, and preserves the original failure when cleanup also fails.
- Generated regex constraints honor the first match chosen by .NET validation. Patterns containing
  literal braces that are invalid in Unicode ECMAScript retain their .NET metadata.

## 0.14.2

### Fixed

- Explicit response declarations use Portia's serializer contract. Query defaults respect compiled
  validation, validated form booleans require presence when omission is rejected, and input/output
  schema components keep directional examples isolated. Numeric bounds account for enum storage;
  uncertain .NET character-class patterns retain their exact rule without a portable pattern.
- Combined plain authenticated-user policies publish handler alternatives. Ambiguous combinations
  of custom policy mappings require one explicitly mapped composite policy.
- Fleet revocation retains terminal workload failures and secondary cleanup diagnostics, including
  when another revoked callback reaches its stop timeout. Single-process coordination cancels all
  revoked or terminating siblings before awaiting their cleanup.
- Workload supervision awaits participant cleanup even when cancellation callbacks throw.
  Notification cleanup failures preserve exhausted retry budgets, and stream patterns stay stable
  across dependency-injection scopes in polling and notification modes.
- Fleet configuration rejects lease durations beyond the Fitz SDK's schedulable maximum.
- Broker fleet qualification publishes start counts before active assignments, preventing takeover
  assertions from observing an earlier count while retaining their ownership checks.

### Changed

- CI, local Compose, benchmarks, examples, and crash-durability qualification use `:latest` Fitz,
  Cassie, and Sqrzl images.
- Documentation focuses on current usage. Superseded migration notes and design plans remain in
  tagged source history; the Fitz integration guide replaces version-specific upgrade pages.
- Startup-validation qualification counts validation calls directly while processing is active.
  The SDK-only MCP cancellation probe records cancellation during startup-marker publication.

## 0.14.1

Read the [0.14.1 migration notes](https://github.com/cntryl/portia/blob/v0.14.1/docs/migration-0.14.1.md) and [contract attributes](docs/contract-attributes.md).

### Added

- Compile-time metadata for standard .NET value annotations (`Required`, numeric `Range`, length,
  regex, email, URL), friendly names, deprecation, defaults, and JSON input/output access. Model
  projects require no ASP.NET Core, OpenAPI, or MCP SDK references.
- Request value validation after authorization and before behaviors, guards, and handlers, including
  local calls, queued workers, streams, and asynchronous acceptance. Generated typed accessors and
  collection counts avoid runtime member scans. Invalid metadata reports `PORTIA031` or an actionable
  configuration error.
- Named typed shared examples with input/output projections for HTTP and MCP, plus endpoint request
  and response examples and typed response-header descriptions.
- HTTP document customization through standard OpenAPI information, servers, contact, license,
  terms, and external-documentation objects.
- Explicit HTTP security schemes, named policy and Portia authorizer mappings, and default/fallback
  authentication-scheme documentation. Advanced mappings distinguish AND credentials, OR alternatives,
  and explicitly anonymous alternatives. OAuth scopes are supplied explicitly.

### Changed

- HTTP nested JSON and MCP inputs share strict constructor/nullability enforcement. JSON-required
  presence is checked before HTTP body-to-query fallback. Local dispatch no longer requires JSON roots.
- Schema component names retain readable structural identities across description, title, default,
  and example edits. Endpoint `WithName` controls operation IDs; duplicates fail generation.
- Schemas follow actual serializer access, ignore and population rules. Conservative portable
  constraints retain exact .NET details through `x-portia-*` annotations when JSON Schema semantics
  differ. Rejected defaults are not advertised as accepted values.
- Generated context metadata replaces the previous description-only callback. Recompile consumers.

## 0.14.0

Read the [0.14.0 migration notes](https://github.com/cntryl/portia/blob/v0.14.1/docs/migration-0.14.0.md). See [OpenAPI descriptions](docs/openapi-descriptions.md)
for configuration and coverage rules.

### Added

- Standard model `[Description]` and literal property `[Display(Description = ...)]` metadata shared
  by OpenAPI and MCP, carried by generated JSON contract/context metadata for NativeAOT.
- Typed endpoint `Describe` selectors for route/query parameters and body properties, and
  `DescribeResponse` for success or status-specific response descriptions.
- `PortiaHttpOptions.OpenApi` with `DescribeSchema<T>`, typed property descriptions,
  shared wire-name `DescribeMember` defaults, and opt-in `RequireDescriptions` validation.
- Description propagation through JSON names, recursive schemas, polymorphic branches, and converter
  representations, with endpoint overrides isolated from shared schemas and responses.

### Changed

- Custom endpoint `Parameter<T>` declarations accept an optional `description` argument.
  Recompile consumers; the previous three-argument CLR signature is removed.

## 0.13.0

Read the [0.13.0 migration notes](https://github.com/cntryl/portia/blob/v0.14.1/docs/migration-0.13.0.md) before upgrading. This release removes
public members, makes one transport member required, and turns several silent misconfigurations into
startup or dispatch errors.

### Changed

- A declared `[RequiresPermission]` runs as an authorization stage, `AuthorizationStage.Permission`
  (150), in the same ordered list as request authorizers. An authorizer registered at that stage runs
  after the declared check. Authorization telemetry reports the check with component name
  `permission` and stage `permission`.
- A request dispatched through a contract it is not handled as (`IRequest` versus `IRequest<TOut>`
  versus `IStreamRequest<TOut>`) throws `InvalidOperationException` naming the request and its
  handled contract, instead of an `InvalidCastException`. Registering one request type with two
  contracts is refused when the registry is composed.
- `IRequestBus.DispatchStreamAsync` rejects a null request or context when it is called, not when
  the returned sequence is first enumerated.
- A declared permission that renders empty or whitespace throws `InvalidOperationException` and the
  permission evaluator is not consulted.
- A reactor or projector that returns an uninitialized `Result` fails with a
  `ProcessorFailureException` that names the component and is not transient, so the hosted worker
  stops instead of retrying to its attempt limit.
- When the operational confirmation of a committed projection batch fails, the
  `ProcessorFailureException` reports stage `Committing` and the committed checkpoint instead of
  stage `Reading` and the earlier checkpoint.
- A Fitz KV projection batch refuses a second commit, or a commit after disposal, with
  `InvalidOperationException`.
- `IQueuedRequest.RetryAsync` is a required member. Its default implementation, which threw
  `NotSupportedException`, is removed.
- `FitzFleetMembership.RunAsync` throws `ArgumentException` when `FleetRunOptions.WorkerId` is not
  set. `FleetPartitionRunner` continues to supply one.
- `FleetRunOptions.ReconciliationInterval` and `PartitionStopTimeout` longer than a timer can
  represent (about 49.7 days) are rejected when the run starts.
- `FleetPartitionRunner` restarts its membership retry backoff after a session in which the worker
  appeared in a ready inventory; earlier failures no longer lengthen later retries.
- When a partition fails terminally and another does not stop within `PartitionStopTimeout`, the
  runner throws the `WorkloadFailureException` and attaches the
  `FleetPartitionTerminationTimeoutException` to its `Data` under `Portia.CleanupException`.
- `ReactorScenario` fails with `InvalidOperationException` when the reactor sends a result-bearing
  or stream request that was not scripted; it previously threw `NotSupportedException`. Its bus
  reports a scripted `Forbidden` or `Unauthorized` response from `AuthorizeAsync`.
- Upgrade `Cntryl.Cassie` to 0.2.0.
- `docs/request-guards.md` is now `docs/request-pipeline.md`.

### Added

- `ReactorScenario.RespondTo<TRequest, TOut>` and `RespondToStream<TRequest, TOut>` script
  responses for result-bearing and stream requests.
- `OperationalAttemptOutcomes`, `OperationalRepairStatuses`, `RepairActions`, and `ProcessorKinds`
  name the string values the operational journal stores. The stored values are unchanged.

### Removed

- `ProjectorRegistration.Run` and `ProjectorRegistration.RunPass`. Run a projector through hosting
  or `ProjectorRunner.RunAsync`.
- `ReactionCommandFailedException`. Portia has not thrown it since 0.9.3.

## 0.12.1

### Added

- `ProjectorScenario.Given(string resource, ...)` and `ReactorScenario.Given(string resource, ...)`
  place events on a named stream resource. A resource the component's pattern excludes fails
  `RunAsync` with `InvalidOperationException`.

### Changed

- Upgrade `Microsoft.CodeAnalysis.*` to 5.12.0 and `Microsoft.Build.Framework` to 18.12.2.

## 0.12.0

### Added

- Provider-neutral mail and SMS senders with Amazon SES, Azure Communication Services, and Twilio
  adapters. A send makes one submission without automatic retries.
- Azure Blob and Google Cloud Storage object storage adapters alongside S3.
  `IObjectStorageTenantResolver.GetObjectKey` and `GetUploadKey` let the application choose final
  and temporary object keys; existing resolver implementations must implement them.

### Changed

- Simplify reactor effect IDs to length-prefixed workload, tenant, reactor, source-event, and
  effect fields. Valid identity text no longer needs exclusions for historical record delimiters.
  This changes previously derived IDs; Portia provides no compatibility derivation or automatic migration.
- `UseOperations(route, configure = null)` activates operations directly. Remove the historical
  `QuiescedWorkerCutover` acknowledgement; single checkpoint ownership and worker fencing remain enforced.

### Removed

- Historical eight-byte Fitz checkpoint decoding and automatic format upgrades; only the current
  versioned opaque cursor encoding is accepted.
- Compatibility-only `FitzKvConcurrencyException`, `TerminalHandlerMissingException`, and
  `LegacyScheduledRequestException` types. Current provider-neutral failures and invalid-envelope handling remain.
- Generated HTTP-binding overloads without declared member names and their legacy lookup path.
  Rebuild consuming applications with the current generator.

## 0.11.1

Read the [0.11.1 migration notes](https://github.com/cntryl/portia/blob/v0.14.1/docs/migration-0.11.1.md) before upgrading MCP HTTP hosts or code
that handles object storage completion failures. Package publication and deployment are separate
release steps.

### Changed

- MCP Streamable HTTP supports only the stateless session mode. Configuring a stateful mode through
  `AddMcpHttp(options => ...)` now fails validation during endpoint mapping or host startup, until
  stateful cancellation is qualified.
- `IObjectStorage.CompleteUploadAsync` reports parts or receipts rejected by S3 (`InvalidPart`,
  `InvalidPartOrder`, `EntityTooSmall`) as `InvalidDataException` instead of `AmazonS3Exception`.
  The session stays open, so the caller can upload corrected parts and complete again. Content that
  fails length or SHA-256 verification still ends the session.
- `FakeObjectStorage` matches that contract: rejected receipts and undersized nonfinal parts leave
  the session open.
- `PORTIA206` allows Core to reference application projects whose names end in `.Abstractions`.
  Common's dependency boundary is unchanged.
- Upgrade AWSSDK.S3 to 4.1.0, JsonSchema.Net to 9.7.0, and Microsoft.NET.Test.Sdk to 18.12.0.
  The Accounts example uses ASP.NET Core instrumentation 1.21.0.
- Upgrade Cntryl.Fitz.* to 4.2.0, which breaks the Fitz API and keeps the Fitz 0.4.0 / Wire 3
  broker requirement. `UseFitzClient` takes the renamed `FitzClient`. Fitz KV reads return the
  `KvGetResult` union, and Fitz analyzers FITZ001–FITZ004 report errors.
- Portia's `net11.0` assemblies compile with .NET 11 Runtime Async, as the .NET 11 libraries and
  Fitz 4.2.0 do. Async methods run as runtime-managed continuations instead of compiler-generated
  state machines, which changes live call stacks seen by profilers and debuggers; exception stack
  traces are unchanged.
- Fitz queue deliveries report an `Attempt` of `0` directly, because Fitz 4.2.0 removed the
  attempt sentinel its wire never filled. Observable values are unchanged.
- An RPC call that reaches a busy Fitz worker, such as a status call made while the previous call's
  scope is still being disposed, now waits for worker capacity within its deadline instead of
  failing at once with `RpcBackpressure`.

### Fixed

- Preserve one asynchronous service scope per MCP HTTP operation in stateless mode, and propagate
  caller cancellation through resource reads and prompt gets. Resource and prompt operations now
  emit bounded, correlated Portia telemetry with sanitized protocol failures. Scope disposal,
  cancellation, deadlines, and exported telemetry are qualified across stateless HTTP and stdio,
  including stdio cancellation on MCP SDK 2.4.0.
- Report a confirmed S3 upload completion as successful when the best-effort staging cleanup that
  follows it fails. Lifecycle rules remove leftover staging data.
- Surface a failed S3 multipart abort's own error instead of a later cleanup failure; retrying the
  abort removes staging data.
- `PORTIA200` counts repeated `partial` declarations of one type once.
- Application structure code fixes decline file operations whose destination is an existing
  directory, in addition to existing files and solution documents.

### Added

- Add MCP descriptions and metadata: `McpEntryOptions.DescribedAs` and `Titled`, prompt argument
  `Required`/`Optional` descriptions, `McpResourceOptions<TOut>.Named`, and
  `McpToolOptions.DescribeProperty`. Generated MCP descriptions include inherited request
  properties, and duplicate tool checks compare property metadata.
- Complete `Cntryl.Portia.Mcp.Testing` parity for prompts and resources: `McpScenario.ListPrompts`,
  `GetPrompt`, `ListResources`, `ListResourceTemplates`, `ReadResource`, and `ConnectStdioAsync`,
  with expectations and snapshots that expose titles, descriptions, annotations, and metadata.
- Add a `fix-application-structure` command to the Portia source checkout's repository tools. It
  applies `PORTIA200` and `PORTIA201` file operations safely, rebuilds, and rolls back on
  collisions or build failure.
- Allow Common features to keep `[PortiaJsonContext]` contexts in `Features/{Feature}/Serialization`,
  matching Core. Any other type in that folder reports `PORTIA204`.
- Accept a static `*DomainEventCatalog` adapter in any feature's `Events` folder. `PORTIA204` and
  `PORTIA209` previously accepted it only in a feature named `Platform`.

### Performance

- Index exact MCP prompt and resource lookups, and avoid repeated work for unmatched resource templates.

## 0.11.0

Read the [0.11.0 migration notes](https://github.com/cntryl/portia/blob/v0.14.1/docs/migration-0.11.0.md) before upgrading. Package publication
and deployment are separate release steps.

### Changed

- Target .NET 11 and require the stable .NET 11.0.100 SDK or a later .NET 11 feature band.
- Upgrade Fitz client packages to 4.1.0 with the existing Fitz 0.4.0 / Wire 3 broker contract.
  Refresh Microsoft packages to 11.0.0, Microsoft.OpenApi and its YAML reader to 3.11.0,
  ModelContextProtocol to 2.4.0, OpenTelemetry to 1.21.0, AWSSDK.S3 to 4.0.104.12, and
  Microsoft.NET.Test.Sdk to 18.11.1. The Accounts example uses ASP.NET Core instrumentation 1.20.2.
- Use C# 15 closed hierarchies for remote request outcomes so consumers can exhaustively handle
  completed, not-dispatched, cancellation-forwarded, and unknown outcomes.
- Parse MCP result and schema snapshots directly into owned JSON elements. Reuse unchanged
  referenced JSON-context registrations and emit processor dispatchers without reparsing generated source.
- Use stable compiler language settings and .NET 11 process capture in repository tooling.
  OpenAPI 3.1 documents now report version 3.1.2; optional initialized JSON properties retain their
  declared defaults when omitted.

## 0.10.0

This entry includes source changes previously prepared under the unpublished 0.9.3 version.
Package publication and deployment are separate release steps.

### Migration

- Read the [0.10.0 migration notes](https://github.com/cntryl/portia/blob/v0.14.1/docs/migration-0.10.0.md) before upgrading operator tooling
  and projector/reactor handlers. Configure the system-operator role, return processor `Result`
  outcomes, propagate failed reactions, and update tests for `ProcessorFailureException`.
- Upgrade Fitz clients and broker together using the [Fitz 4 guide](https://github.com/cntryl/portia/blob/v0.14.1/docs/fitz-4-upgrade.md).

### Added

- Add one status RPC per hosted projector or reactor, with a shared `IProcessorStatusClient`.
  Status loads the native checkpoint, samples source backlog, and includes available operational
  failure evidence. Endpoints follow workload ownership and require the role configured through
  `PORTIA_SYSTEM_ADMIN_ROLE`. Existing operational policies can further restrict tenant or global
  read access, without requiring application developers to implement a new policy.
- Add the optional `IDomainEventProgressReader` capability, implemented by Fitz and the in-memory
  event store. Fitz reports bounded backlog measurements without scanning the complete history;
  unknown exact counts retain a known lower bound.
- Add `RequestQueueOptions` and `EnqueueWithOptionsAsync` for initial queue delay and per-message
  TTL, with explicit-metadata and parent-context variants. Existing `EnqueueAsync` calls retain
  their behavior; TTL starts at publication and includes initial delay.
- Add `QueueRunnerOptions.RetryDelay` and native Fitz NACK for abandoned deliveries. Null uses
  the consumer visibility timeout, zero permits immediate redelivery, and a positive whole-second
  duration defers it. Only the default delay falls back to reservation expiry when NACK is unsupported;
  an explicit retry delay must be supported, and other NACK failures propagate.
- Add opt-in application structure diagnostics (`PORTIA200`–`PORTIA213`) for the Common/Core/Api/Worker
  layout, with code actions for splitting files, filenames, namespaces, and explicit schema versions
  where the host can safely apply file changes.
- Add `Cntryl.Portia.Cassie` with `CassieProjectionRepository`, shared metadata initialization,
  native transaction commands, stable scope keys, and `AddCassie`/`AddCassieProjection` composition.
- Add a pinned Cassie Compose service and required CI integration tests for public projection-store
  conformance and the complete Fitz-to-Portia-to-Cassie account projection and query flow.

### Changed

- Require the authenticated role selected by `PORTIA_SYSTEM_ADMIN_ROLE` for all operator surfaces,
  including direct operations API calls and administrative MCP discovery and repair endpoints.
  Existing deployments must configure that role and include it in operator credentials. Recovery
  permissions and exact operator approvals remain separately required.
- Add `PortiaOperations.Create` for applications constructing the operational API with an
  application-configured operator role; normal Fitz composition supplies that configuration.
- Upgrade Fitz client packages to 4.0.0 and pin the compatible 0.4.0 / Wire 3 broker image.
  Refresh ModelContextProtocol packages to 2.3.1, JsonSchema.Net to 9.6.0, and the BusyBox utility
  image to 1.38.0. Other dependency floors include Microsoft packages at 10.0.14, Microsoft.OpenApi
  at 2.13.0, and the stable .NET 10.0.403 SDK.
- Document Fitz's broker-wide `FITZ_QUEUE_MAX_ATTEMPTS` setting while retaining unavailable
  durable delivery attempts and positive `TerminalAttempt` rejection in Portia's Fitz adapter.
- Projector handlers receive `IProjectorContext<TEvent>` with `Trigger`, `Source`, and shared `Batch`
  metadata. Batch handlers receive ordered lists of typed contexts.
- Projector and reactor handlers, including manual overrides, return `ValueTask<Result>`.
  `SendReactionAsync` returns the command result for direct propagation by reactor handlers.
- Permanent handler results stop hosted workloads immediately. Transient results and exceptions
  use bounded backoff with authoritative checkpoint reload and fresh DI scopes.
- Runner failures expose `ProcessorFailureException` with the source range, checkpoint, stage,
  declared error or original exception, and any secondary projection cleanup failure. Hosted logs
  report retry and stop decisions.

### Fixed

- Make operational attempt starts idempotent after a lost journal acknowledgement. Preserve tenant
  cursor progress across extraction failures and permit retry after subscription cleanup faults.
- Await revoked workload cleanup even when cancellation callbacks fail, and surface fatal Fitz
  listener failures while cancelling and awaiting the remaining listeners.
- Generate concrete conditional registrations, preserve containing types during namespace repair,
  and keep explicit generated event catalogs usable across friend assemblies.
- Preserve existing effect-ID bytes while rejecting ambiguous legacy identity boundaries and
  malformed UTF-16 effect names, with explicit migration guidance for affected identities.
- Resolve generated HTTP JSON members by their declared identity, including resolver-renamed and
  reordered metadata, and describe those same names and member options in OpenAPI.
- Include the request scheme in same-origin fallback checks when fetch metadata is absent.
- Reject NUL and malformed UTF-16 in persisted framework identities while preserving existing
  valid checkpoint key bytes. Reserve a Fitz KV projection batch before asynchronous acquisition
  so overlapping begins cannot retarget its data transaction.
- Reject rebuild generations for manually driven reactors. Invalidate queued repair plans when
  their failure or authoritative progress is no longer current. When native progress supersedes a
  running projection repair after acknowledgement loss, preserve an indeterminate outcome and
  require a newly approved resume rather than replaying the old source set.
- Keep event catalogs unchanged after rejected registrations; infer contracts for conditional
  sender calls and escape permission property identifiers in generated C#.
- Isolate rebuild data in the Fitz KV balance example and document generation namespace ownership.
- Fix application structure diagnostics for top-level types, generic filenames, ownership,
  registration reporting, and value construction. Add scoped Fix All support where the host can
  safely apply the requested changes.
- Give generated registration, HTTP binding, and event catalog helper types assembly-specific
  identities, preventing CS0436 conflicts when a consumer grants access to a friend assembly.
- Avoid a PORTIA202 Fix All null dereference when constructor references occur in source-generated
  files, including System.Text.Json contexts. Generated references are regenerated after the move.
- Give valid assembly-wide `[PortiaJsonContext]` declarations a home at the Common/Core project
  root. Recognize existing projection persistence contracts in Repositories, and explain that
  Common enums belong in Models rather than Values.
- Align Core structure diagnostics with the application layout: recognize shared Events, Execution
  and Hosting folders, nested role areas, and capability, source, action, error, execution and model
  roles while retaining type-role checks. Keep aggregate roots and directly referenced rule or state
  collaborators in Aggregates, allow request guards and pipeline behaviors in Execution, accept
  action and operation catalogs, and accept behavior methods on immutable record values.

- Reload operational state after a competing Fitz transaction rejects an operator write, preserving
  current plan and approval checks while allowing cancellation during conflict recovery.
- Count Fitz wire frames in the append benchmark and record the client package version.
- Emit shared event, JSON-context, and inferred request registrations once per compilation instead
  of copying them into each interceptor, keeping generated source growth additive. Apply shared
  registration once per builder and compilation, with retry after failed initialization.
- Keep non-event type aliases from disabling event-name filtering, and use exact-sized generated
  batch buffers instead of repeatedly growing lists.

### Known limitations

- `PORTIA200` file splits and `PORTIA201` file renames remain unavailable to `dotnet format`'s
  MSBuildWorkspace host. Added files become explicit `Compile` items that collide with SDK default
  compile globs, and document renames are not persisted reliably. The provider keeps these actions
  disabled in that host to protect consumer builds; see [issue #174](https://github.com/cntryl/portia/issues/174).

## 0.9.2 - 2026-10-28

### Added

- Add `TenantId` request binding, tenant-aware request authorization, tenant directories and typed
  tenant projection reads.
- Add `RequestError` factories and implicit conversions for concise `Result` handling.
- Add feature-local registration guidance and update the Accounts example and onboarding guides.

### Fixed

- Preserve JSON metadata diagnostics for body members of converted request roots used by mutating
  HTTP endpoints.
- Include tenant identifiers as string items and values in OpenAPI collection schemas.

## 0.9.0 - 2026-10-22

### Added

- Add `IIdentifiedRequest` and immutable logical identity binding across direct, HTTP, MCP and
  worker transports, preserving execution attempts and rejecting empty or conflicting identities.

### Fixed

- Reject conflicting JSON/form duplicates of mutation route parameters while allowing omission.
- Preserve fixed typed operation identity through scheduling and sender default overloads.
- Drain the example telemetry collector before asserting its asynchronously batched output.

## 0.8.1 - 2026-10-19

### Changed

- The repository requires the .NET 10 SDK family, with a 10.0.400 minimum and latest-feature-band
  roll-forward. It no longer pins one SDK patch release.

### Added

- Add typed remote RPC outcomes that distinguish completed results, calls not dispatched, a
  cancellation signal forwarded by the transport, and unknown results after dispatch.
- Add a packed Account CQRS example and OpenTelemetry recipe for API and worker hosts.

### Fixed

- Preserve declared OpenAPI root and value nullability for mapped JSON schemas.
- Reuse OpenAPI response components for Portia's default problem and unauthorized responses.
- Keep nullable HTTP result types in generated signatures while using runtime-compatible types for
  serialization and OpenAPI metadata.

## 0.8.0 - 2026-10-17

### Changed

- Upgrade to Fitz .NET 2.0.0 and the compatible 0.2.0 broker. Existing deployments require a
  coordinated broker migration; see [the migration guide](https://github.com/cntryl/portia/blob/v0.14.1/docs/migration-0.8.md).
- Terminal queue failures now use an optional observer and remain unacknowledged after observation.
  The transport controls redelivery and dead-letter policy, so observer effects must tolerate replay.
- The `terminal` value of `portia.request.delivery.count` now describes an unacknowledged terminal
  delivery; warning event 1005 says the transport retains it.
- KV checkpoint, projection, and tenant-directory writes default to `Buffered`, with explicit
  `Sync` overloads. Authoritative event-stream commits remain synchronous.
- `InMemoryRpcClient.CallAsync` returns `RpcCall`, validates timeout budgets, enforces deadlines
  independently of worker cooperation, and reports cancellation outcomes consistently.
- Refresh stable dependencies and pin the .NET SDK to 10.0.402. Retain package locks for tests and
  executable hosts; reusable libraries resolve through central package versions.

### Added

- Application-owned OpenAPI schema type mappings support converter-backed JSON contracts,
  including nested collections, dictionaries, nullable values, and recursive schemas.

### Fixed

- MCP tool input schemas now mirror strict binding requiredness and setter nullability for each
  configured JSON contract; unsupported root converter shapes fail during registration.

## 0.7.0 - 2026-10-02

### Added

- Runtime, Fitz append and compiler benchmark harnesses with reproducible campaign scripts
  (`scripts/runtime-campaign.sh`, `fitz-append-campaign.sh`, `compiler-campaign.sh`). They pin the
  source commit and publish no measured results; baselines are collected by running the scripts.
- Request scenarios accept caller cancellation for commands, queries and streams. Finite stream
  overloads collect a positive maximum and dispose enumeration and the asynchronous scope.
- Compiled manual processor example distinguishes bounded passes from commit batch size and
  resumes a 4,097-event history through returned checkpoints.

### Fixed

- `InMemoryEventStore` seeds a stream in near-linear allocation by indexing committed event IDs per
  stream instead of rebuilding the set on every append. Duplicate rejection, atomic rejection,
  optimistic concurrency and cursor ordering are unchanged.
- Queue, notice and schedule outcome/fault logs retain delivery trace/span correlation through
  disposition and scope cleanup, with one exception event per fault and unchanged span counts.
- Dashboard queries are verified against actual Prometheus 3.15.0 exports using stable OTLP
  1.19.1, cumulative temporality, translated suffixes and explicit histogram buckets.

- Terminal unexpected queue read faults record one fault, one terminal warning, and one terminal
  disposition before continuing; classified envelope and ownership policies remain intact.
- Linked deliveries start independent roots under ambient activities, and received wire context
  is marked remote for sampling. Request telemetry classifies the actual exception, retains stream
  preflight exception events, and balances active counts.
- Development commands exclude both live integration categories; MCP and serializer documentation
  describe the existing tools/resources/prompts and generated metadata contracts.

- `PORTIA107` diagnoses discarded immutable request assertions and expression-bodied void callbacks.
- JSON context factories use injective assembly/context identities; referenced compiled factory metadata
  remains supported. `PORTIA030` diagnoses unusable contexts before factory or registration emission.
- `PORTIA016` diagnoses unsupported HTTP method groups and expression-tree mappings at compile time;
  fallback guidance names the ASP.NET Core package that owns HTTP generation.

- Aggregate replay now discards an instance after every `Apply` exception, including missing
  handlers and overrides. Pre-application validation remains retryable; recover application failures
  with a fresh aggregate.
- Processor record/context capacity is bounded by both effective batch size and pass budget.
- Projector/reactor scenarios drain complete finite histories across bounded passes, retaining
  projector resumption and full reactor replay on each separate run.
- Event-store conformance checks original payloads and complete metadata across read/resume paths.
- Structural event assertions compare public instance fields as well as publicly readable properties;
  private getters, static members, and indexers are excluded.

- Request pipeline continuations now retain their originating invocation and behavior position.
  Retained delegates cannot execute a later, nested, or concurrent request; existing single-use
  and behavior-lifetime rules apply to commands, queries, and streams.

## 0.6.2 - 2026-09-28

### Upgrading

- Reference `Cntryl.Portia.Analyzers` in each project that uses Portia diagnostics, code fixes, or
  source generation. `Cntryl.Portia.DependencyInjection` no longer carries those assets, so projects
  can use Portia tooling without taking a dependency on DI.

### Improved

- Publish Portia analyzers, generators, and code fixes as the standalone
  `Cntryl.Portia.Analyzers` package, independently of dependency injection. The ASP.NET Core
  package retains its HTTP-specific generator and interceptor configuration.

## 0.6.1 - 2026-09-28

### Added

- Tenant-scoped object storage contracts and an AWS S3 adapter, including protected staged uploads,
  integrity verification, conditional promotion, bounded downloads, and tenant isolation.
- Explicit MCP resource and prompt registrations for HTTP and stdio hosts, with visibility policies,
  request-bus dispatch, and resource/prompt telemetry.
- Tenant selection in projector and reactor test scenarios, plus `AggregateScenario` shortcuts for
  committing successful operations.

### Improved

- Testing scenarios compare event payloads structurally, including nested objects and collections,
  without treating attached event metadata as payload.
- PORTIA105 and PORTIA106 now give projection-specific guidance to inject a narrow application query
  interface for preflight reads; the same approach is documented for guards and authorizers.

### Fixed

- Scheduled firings now survive transient actor-validator outages through bounded retries. Tenant
  rosters can use durable Fitz KV snapshots to resume after restart without replaying their full
  lifecycle history.

## 0.6.0 - 2026-09-24

### Upgrading

- Remove any reference to `Cntryl.Portia.Analyzers`. Its analyzers now ship inside
  `Cntryl.Portia.DependencyInjection`, and the standalone package is no longer produced; a leftover
  0.5.x reference reports PORTIA101 and PORTIA107 twice and keeps reporting the retired PORTIA103.
- Resolve Portia's JSON options with `GetRequiredKeyedService<JsonSerializerOptions>(PortiaServiceKeys.Json)`
  instead of the unkeyed `JsonSerializerOptions`.
- Register exactly one `IWorkloadCoordinator` for workers: call `UseSingleProcessWorkloads()` for a
  single replica, or use Fitz coordination.

### Breaking

- `AddWorkers()` no longer falls back to running every workload in-process; startup fails unless
  exactly one `IWorkloadCoordinator` is registered. Log event 1006 is removed.
- `PortiaTelemetry` recording helpers are internal; only `SourceName`, `Version`, the activity-name
  constants, `ActivitySource`, and `Meter` remain public. `MultiTenantRunner` has one constructor.
- Portia's `JsonSerializerOptions` are a keyed singleton under `PortiaServiceKeys.Json`. An
  application's own `JsonSerializerOptions` registration no longer becomes Portia's wire format.
- `JwtRequestActorValidator` maps inbound claims by default, as ASP.NET Core's `JwtBearer` does, so a
  worker sees the same `Name`, `NameIdentifier`, and roles as the HTTP pipeline. Pass
  `mapInboundClaims: false` when the API turns mapping off (including through
  `JwtSecurityTokenHandler.DefaultMapInboundClaims`).
- MCP tool failures carry their details in `_meta["portia/error"]` (`kind`, `message`,
  `isTransient`) instead of `structuredContent`, which the protocol requires to match the tool's
  output schema. `McpCallSnapshot.Error` exposes them.
- An anonymous caller sending `Prefer: respond-async` is answered synchronously instead of with 202:
  a worker has no credential of theirs to validate again, so the request could never have run.
- `TenantId` validates its value (not blank, no `/` or `*`, not `{tenant}`) where it is constructed.
- `TestPermissionEvaluator.EvaluatedPermissions` is an `IReadOnlyList<string>` snapshot.
- PORTIA103 is retired: a type that handles several requests is supported, and the rule could not
  tell intent apart.

### Added

- `AggregateScenario`, `ProjectorScenario`, and `ReactorScenario` test components, bare-event `Given`,
  and payload-only `DomainEvent` equality, so events compare with `Assert.Equal`. See
  `docs/testing.md`.
- PORTIA107 warns about a test scenario that is never awaited.
- `Uuid` serializes as a JSON dictionary key.
- `PortiaHttpBinding.HasCredentials` for generated endpoints.

### Fixed

- An aggregate operation that throws, or an event handler that throws part-way through, discards its
  pending events and invalidates the instance instead of letting a later save commit them.
- The queue runner never dead-letters a handled request whose acknowledgment fails, leaves a delivery
  whose reservation was lost to the transport, treats host shutdown as cancellation, and stops the
  hosted runner on an unusable `QueueRunnerOptions.TerminalAttempt` instead of restarting forever.
- Fitz queue deliveries release their reserved item, stop lease renewal before acknowledging, and drain
  buffered wake-up notifications; an overflowing subscription counts as one wake-up and resubscribes
  instead of faulting.
- A failed SSE keep-alive stops and waits for the idle source, so its cleanup runs.
- A notifier that fails to subscribe falls back to polling with backoff instead of faulting the
  workload host.
- `ConfigureWorker` declarations see and keep application registrations in either order, and
  `UseSingleProcessWorkloads()` is idempotent.
- A `with` copy of a domain event starts without metadata.
- `InMemoryRpcClient` matches wildcard routes and is thread-safe.
- Analyzer and generator false positives removed across PORTIA002, 005, 012, 016, 025, 026, 027, 100,
  101, 104, 105, and 106; generated code compiles for keyword namespaces, large decimal defaults, and
  `required` members. PORTIA015 and PORTIA025 fire even with analyzers turned off. The PORTIA025 code
  fix offers one action per context and never edits generated files.
- Exception messages that reach logs and traces no longer carry tenant, route, or aggregate
  identifiers; the identifiers remain on exception properties.

### Changed

- Telemetry no longer reports faults that are not: a stream the consumer stops early records
  `canceled`, a failed processor batch records no lag or event count, and a client abort on a unary
  endpoint is not logged as a fault.
- Conformance suites reject concurrent-append races, cross-stream ordering, per-record cursor and
  identity defects, synchronous deduplication races, and resource-scoped checkpoint sharing.
- MCP endpoints reachable from browsers must configure ASP.NET Core `AllowedHosts` to prevent DNS
  rebinding; `docs/mcp.md` explains how.

## 0.5.6 - 2026-09-23

### Fixed

- `SingleProcessWorkloadCoordinator` now cancels and awaits every remaining workload when a
  workload faults. When more than one workload faults together, `RunAsync` fails with an
  `AggregateException` holding every fault instead of only the last one; a single fault is still
  rethrown as-is.
- `EventSourcedTenantDirectory` bounds each commit-notification wait by its poll interval, so a
  notification lost to a reconnect or bounded subscription buffer no longer stalls tenant discovery
  until the next lifecycle commit.
- `FitzScheduledRequestConsumer` now records a firing as lost, without validating its system
  identity or dispatching it, when the embedded request's declared schedule route does not resolve
  to the fired route. Previously an entry could run another route's schedulable request as the
  principal approved for the fired route.
- A fired schedule entry that `FitzScheduledRequestConsumer` cannot translate now also records a
  `validation`-stage runner fault naming only the failure type, so every lost firing has a logged
  reason. Previously only the generic lost-delivery warning was emitted.
- Disposing a Fitz event-store subscription whose pending wait faulted now releases the Fitz
  subscription instead of rethrowing that fault and leaking it.
- `FitzEventStore` pattern reads now fault on a record whose stream metadata disagrees with the
  broker-reported record route.
- `EventStoreConformance` now writes same-named streams in another realm and another area and
  fails a store whose pattern read returns them, and rejects an append that expects a position
  ahead of the stream as well as behind it.
- `ProjectionStoreConformance` now derives identities for the live projector in another realm and
  another area and fails a store whose checkpoints or data are not independent across them, such as
  one keyed by component and rebuild generation only. Probes must accept those identities.
- An unauthenticated caller of the MCP Streamable HTTP endpoint now runs as an anonymous actor, so
  Portia's request authorization fails closed. Previously a registered `IMcpActorProvider` supplied
  its actor to such callers; the provider now applies only to stdio.
- MCP tool binding now rejects a missing or `null` argument for a constructor member that is
  neither nullable nor defaulted with a `Binding` failure, matching generated HTTP binding.
  Previously the handler received `null` or the type's default value.
- Generators no longer emit uncompilable source for types generated code cannot name: a
  `file`-local type, or a type nested in a private, protected, or `private protected` type. Such a
  transported request, component, projector, or reactor now reports `PORTIA015`, an HTTP mapping
  `PORTIA016`, a registration call `PORTIA018`, and such a domain event is left out of generated
  registration, as the event catalog already did for private nested events.
- Generated `Add<Request>()` names are disambiguated across every emitted name, so
  `Billing.Charge`, `Sales.Charge`, and `Other.BillingCharge` no longer produce two
  `AddBillingCharge` methods. `Other.BillingCharge` now registers through `AddOtherBillingCharge`.
- Generated string literals escape control characters, so a discriminator, route value, or
  `RequiresPermission` template containing a newline no longer breaks the build.
- `PORTIA011` now rejects a `RequiresPermission` token that names a property whose getter generated
  code cannot call, instead of emitting code that fails with `CS0122`.
- HTTP bindings emit `double.NaN`, `double.PositiveInfinity`, `double.NegativeInfinity`, and the
  `float` equivalents for non-finite parameter defaults.
- `PORTIA018` names the rejected type instead of repeating the role.
- `PORTIA100`–`PORTIA103`, `PORTIA105`, and `PORTIA106` report once per type instead of once per
  partial declaration.
- The `PORTIA025` code fix writes global-qualified `typeof(global::...)` roots, so a root no longer
  binds to a same-named child namespace of the JSON context's namespace.

## 0.5.5 - 2026-09-22

### Fixed

- OpenAPI export now preserves the `string`/`uuid` item schema for collections of `Uuid` values.

## 0.5.4 - 2026-09-21

### Fixed

- `FitzEventStore` now normalizes Fitz append-session admission contention into
  `EventStreamConcurrencyException` before a session is acquired. Stale-position contention after
  acquisition remains separately classified, and Portia does not retry business commands.

### Changed

- Updated the synchronized Cntryl.Fitz package family to 1.4.2, which exposes named constants for
  stale stream positions and active append-session contention.

## 0.5.3 - 2026-09-21

### Added

- Tenant-directory replay, catch-up, and cursor diagnostics report bounded read duration, event
  volume, active-tenant counts, and safe outcome tags without exposing tenant or cursor identities.

### Fixed

- OpenAPI export preserves the type, UUID format, nullability, and null default of optional nullable
  UUID record parameters.
- Domain-event duplicate-discriminator analysis no longer treats nullable and non-nullable spellings
  of one CLR event type as separate registrations.
- Commit-time aggregate concurrency conflicts now remain safe transient conflicts across HTTP and MCP
  ingress, without automatic command retries or storage-detail disclosure.
- MCP tools now bind nested object and array arguments through their source-generated request metadata.

### Changed

- Refreshed compatible direct NuGet dependencies and lock files.

## 0.5.2 - 2026-09-18

### Changed

- A hosted projector whose `FitzKvProjectionStore` repository was constructed for a different
  projector name now stops the host when it starts, naming both, instead of failing its first
  checkpoint load and retrying until the consecutive-failure limit. A repository driven outside
  hosting still throws on its first checkpoint load.
- Updated the Portia Fitz adapter and its packed integration consumer to the synchronized Cntryl.Fitz
  1.4.0 package family. Fitz 1.4.0 adds `IKvTransaction.Route` and a
  `KvDirectory<T, TKey>.QueryAsync` overload that takes an open transaction, so a
  `FitzKvProjectionStore` repository can page a `Cntryl.Fitz.Extensions` directory through the
  transaction `BeginReadAsync` returns. An application that references `Cntryl.Fitz.Extensions`
  1.4.0 must also run `Cntryl.Fitz.Core` 1.4.0 — the 1.3.x transaction does not report its route,
  so that overload throws `NotSupportedException` — which this update supplies transitively.

## 0.5.1 - 2026-09-18

### Breaking

- `FitzKvProjectionStore` is now constructed with the name of the one projector it serves — the ID
  the projector is registered under with `AddProjector` — and throws on a checkpoint load or batch
  for any other workload name. A repository whose projector is registered under a different name now
  fails on its first checkpoint load instead of committing to a resource its reads never open.
- Removed `FitzKvProjectionStore.RouteFor`, added in 0.5.0. Hand-supplied component names and realms
  silently derived an empty resource on any mismatch. Query-side reads now open their transaction
  through the protected `BeginReadAsync(realm)`, which derives the resource from the repository's own
  projector name.

### Added

- `FitzKvProjectionStore.BeginReadAsync(realm)`, which opens a read-only transaction on the resource
  the repository's projector writes for one realm. It throws while a batch is open on the same
  instance, because it cannot see that batch's staged writes; reads during a batch go through
  `Transaction`.

## 0.5.0 - 2026-09-18

### Breaking

- `FitzKvCheckpointStore` and `FitzKvProjectionStore` now treat their configured route as a base and
  transact against one derived Fitz KV resource per workload: one component in one realm, so each
  tenant of a `PerTenant` reactor or projector has its own resource. Fitz KV locks a whole resource
  for a read-write transaction's lifetime, so before this change every reactor behind
  `UseKvCheckpoints`, every tenant of one per-tenant component, and every projector given the same
  route contended for one lock. Under load those conflicts reached the consecutive-failure limit and
  stopped the host. There is no migration: after upgrading, every reactor replays from the start of
  its pattern once and every projection rebuilds once, so reactor effects must be replay-safe before
  you upgrade.
- Query-side reads of a `FitzKvProjectionStore` repository's data must now open their transaction
  on `FitzKvProjectionStore.RouteFor(route, componentName, realm)` instead of the base route.

### Added

- `FitzKvProjectionStore.RouteFor`, which names the resource a projector workload's data and
  checkpoint live in.

### Changed

- Reorganized source, test, benchmark, and smoke-consumer projects by capability, with shared
  global usings and clearer project boundaries.
- Documented the formatter requirements used by the repository and CI.

## 0.4.4 - 2026-09-17

### Fixed

- OpenAPI schemas now describe Portia `Uuid` values as strings with the `uuid` format, including
  nested request and response properties, route parameters, and direct response values. Generated
  clients no longer encounter empty, untyped schemas for UUID-backed fields.

### Changed

- Updated the Portia Fitz adapter and packed integration consumer to the synchronized Cntryl.Fitz
  1.3.0 package family.

## 0.4.3 - 2026-09-17

### Changed

- Updated the Portia Fitz adapter and its packed integration consumer to the synchronized
  Cntryl.Fitz 1.2.0 package family.

## 0.4.2 - 2026-09-17

### Added

- `AggregateOutcome.CommitOnSuccess(result)` removes the routine commit/discard ternary by committing
  successful results and discarding failed results. Untyped and value-returning operations are both
  supported; exceptional policies such as committing a failed audited operation remain explicit through
  `AggregateOutcome.Commit(result)`.

## 0.4.1 - 2026-09-17

### Changed

- Updated the Portia Fitz adapter to the synchronized Cntryl.Fitz 1.1.0 package family. Fitz
  remains byte-oriented; applications can pair it with Cntryl.LexKey 0.1.2 and pass
  `LexKey.AsMemory()` without copying.

## 0.4.0 - 2026-09-16

### Added

- `PORTIA025` is registration-driven and accepts JSON roots advertised by referenced assemblies.
  `[PortiaJsonContext]` now emits editor-hidden assembly markers and AOT-safe context factories, so
  endpoints and MCP tools can reuse contract metadata without duplicating `[JsonSerializable]` roots;
  runtime composition still rejects any advertised root that the composed resolver chain cannot serve.

- `EventStreamPattern.ForTenant(area, resource)` declares an unbound tenant workload template.
  Per-tenant workloads require templates, global workloads require exact patterns, the reserved
  template realm cannot be recreated through `ForPattern`, and manual runners reject unbound templates.

- `Cntryl.Portia.Mcp.Testing` provides an assertion-framework-neutral `McpScenario` over the official
  Streamable HTTP client. It snapshots tool catalogs, schemas, hints, metadata, text, and structured
  results while preserving authentication on the caller-owned `HttpClient`.

- `IRequestGuard<TRequest>` adds reusable asynchronous preflight for commands and result-bearing
  queries. Generated `AddRequestGuard<T>()` registrations are scoped and reflection-free, match
  concrete requests or application-owned request-family interfaces by assignability, and execute
  in registration order inside pipeline behaviors immediately before the handler. The first
  ordinary `Result` failure short-circuits handling; query failures retain the same `RequestError`,
  successful guards preserve the handler result, and fresh queue redeliveries rerun fresh scoped
  guards. Streamed requests run matching guards before their first item and end with
  `RequestGuardException` on failure, which HTTP streaming maps to a problem response. Each guard
  records `portia.guard.duration`, and one type cannot be both an authorizer and a guard.

- `PortiaBuilder.RequireAuthorization()` makes authorization fail closed at the composition root.
  Every registered request then needs an applicable authorizer, `[RequiresPermission]`, or
  `AllowAnonymous<T>()` (concrete request or family). Hosted startup lists unprotected requests and
  dispatch refuses them; applications that do not opt in are unchanged.

- `IAggregateExecutor` executes one operation against one hydrated aggregate. The handler returns
  `AggregateOutcome.Commit(result)` or `AggregateOutcome.Discard(result)`, deciding the caller's result
  and the persistence of everything the operation produced independently; Portia hydrates, invokes,
  and commits atomically, never retries conflicts, and invalidates an instance whose pending records
  were discarded. `IAggregateReader` and `IAggregateWriter` expose the repository's read and write
  capabilities, and `AddPortia()` registers all of them.

- `PORTIA105` and `PORTIA106` warn when a request guard or authorizer takes a known effect-capable
  dependency, and `PORTIA100`/`PORTIA102` recognize the new aggregate writer, reader, and executor.

- `RequestScenario` in `Cntryl.Portia.Testing` runs a request through the real lifecycle and asserts
  authorization, guards, handling, results, values, and stream items with an immutable, awaitable
  expectation chain. `Cntryl.Portia.Testing` now depends on `Cntryl.Portia.Core`.

- Generated HTTP endpoints bind each request member by cascading route, body, then query string,
  so POST/PUT/PATCH members the body omits can come from the query without request-type attributes.
  Scalar-only bodies bind from `application/x-www-form-urlencoded` and `multipart/form-data` forms
  as well as JSON, using the JSON wire names, and OpenAPI describes both form content types. A POST
  whose scalar members all arrive in the query no longer requires a body. `FromQuery(x => x.Member)`
  on the mapping binds a member only from the query string and documents it as a query parameter. Form posts validate antiforgery tokens, and without a
  registered antiforgery service they return 415 and OpenAPI omits the form content types unless
  the endpoint calls `DisableAntiforgery()`, so default form binding cannot open a cross-site
  request forgery path. `MapPortia*` `configure` overloads add an `OnBind` escape hatch for custom request
  binding and an `OnResult` hook for post-operation HTTP handling such as cookies, headers, and
  redirects; a queuable endpoint with `OnResult` stays synchronous and ignores `Prefer: respond-async`.
  Declared custom bodies are completely size-validated before `OnBind`, including chunked requests.

- Optional `Cntryl.Portia.Mcp` and `Cntryl.Portia.Mcp.AspNetCore` packages expose explicitly
  selected `ICallable` requests as generated MCP tools over stdio or stateless Streamable HTTP.
  `AddMcpTool<TRequest>()` stays in the shared Portia composition root, derives names, descriptions,
  and JSON Schemas from existing request metadata, and dispatches through the normal `IRequestBus`
  actor, authorization, pipeline, result, cancellation, and diagnostics boundaries. HTTP activation
  composes with standard endpoint conventions; stdio requires an explicit actor policy.

- MCP hosting now keeps stdio protocol output free of console logs, emits object-shaped structured
  results for wire compatibility, validates tool names and descriptions, preserves bounded error
  kinds in telemetry, and records unexpected faults without disclosing them to clients. HTTP
  activation is explicit through `AddMcpHttp()`, honors `PortiaHttpOptions.MaxJsonBodyBytes`, and no
  longer alters unrelated `WebApplication` builds. XML summaries retain common documentation markup
  and inherit documentation when source is available, with a stable fallback for contracts
  assemblies that do not publish XML documentation.

- Document the accepted platform boundary: Fitz is the authoritative event and distributed
  fabric, Portia owns application and projection execution semantics, Cassie is the first-party
  SQL/graph/time-series/vector read-model engine, and PostgreSQL, Snowflake, or another backend
  remains an ordinary userland `IProjectionStore` integration rather than requiring a Portia fork
  or generic storage DSL.
- The optional `Cntryl.Portia.Telemetry` package adds idempotent `OpenTelemetryBuilder.WithPortia()`
  registration for Portia traces, metrics, and the standard `ILogger` bridge. Applications retain
  ownership of exporters, resources, sampling, filtering, endpoints, and credentials; no existing
  Portia package gains an OpenTelemetry dependency.

- The package smoke consumers map the local package folder in their own `packageSourceMapping`.
  The repository root maps every package to nuget.org and a nearer mapping replaces rather than
  extends it, so a cold restore could not see the freshly packed smoke packages and resolved a stale
  version or failed outright; the step only passed against a warm global package cache.
- Every package declares `PackageTags`.
- Portia is licensed under the Apache License, Version 2.0. Every packable project declares the
  `Apache-2.0` SPDX expression, so a consumer's license scanner resolves the terms from the package
  itself, and packing now fails if a packable project declares no license at all.

### Fixed

- Oversized unknown-length form bodies still return 413 when antiforgery performs the first form
  read and wraps the body-limit exception. Configured HTTP routes validate the route builder's
  actual endpoint sources before Portia startup schedules and workers can act; route groups retain
  their complete ancestor prefix during validation.
- `PORTIA018` rejects guards scoped directly to `IStreamRequest<T>` as well as concrete and
  application-owned stream-only request types, instead of accepting a guard that streaming
  dispatch can never execute.
- Queue workers reject a zero terminal attempt, and Fitz workers reject any configured terminal
  threshold before connecting because Fitz 1.0 does not expose durable attempt counts. Malformed,
  incomplete, wrong-kind, invalid-metadata, and invalid known-contract queued envelopes use
  `DeserializationFailure` only when a terminal handler exists; otherwise they remain transport-owned.
  Only structurally valid unsupported envelope versions, unknown contract/version pairs, and
  unclassified read failures remain retryable,
  reaching `RetryLimitReached` only at a durable threshold with a handler. Failed lazy fields are not reread.
- Workload registration names are the stable hosted projector/reactor ownership, checkpoint, and
  effect identities; constructor-selected names remain defaults for manually driven components.
  Fitz requires an application name or explicit fleet configuration only when the effective
  coordinator is Fitz, so request-only listeners and custom-coordinator workloads remain valid unnamed.
- Scheduled Fitz workers require an application `IScheduledRequestActorValidator`, resolved from a
  fresh dependency-injection scope for every attempt. Definite rejection drops the firing; thrown
  and transient-result failures make at most three attempts with cancellable one- and two-second
  host-clock delays. Each failed attempt is observable, exhaustion loses only that firing, and later
  route notifications continue. Retries wait off the route's read loop (at most 32 pending per route),
  so healthy firings are not delayed behind a retrying one and may be delivered ahead of it.
  Asserted route, subject, and issuer values no longer mint a system principal directly.
- Reactor checkpoint writes use a private compare-and-save path when backed by Fitz KV, preventing a
  stale worker from overwriting newer progress without changing the public checkpoint contract.
- Authenticated HTTP requests using `respond-async` require a portable Bearer credential. Synchronous
  cookie/API-key requests, Bearer queue dispatch, and authorized anonymous queue dispatch retain
  their existing behavior.
- `PORTIA029` reports invalid custom transport IDs at compilation. Transport generator inputs compare
  transport lists structurally, nullable null defaults are omitted from OpenAPI schemas, bare-root
  recursive MCP references are rewritten, and the partial-component code fix preserves declaration
  trivia under warnings-as-errors.
- Publishing separates read-scoped verification and immutable package preparation from the
  write-scoped tag/package job. The exact-SHA tag is established and read back before package push.

- CI restores the locked dependency graph explicitly before formatting, and the lock files match
  the currently published `Cntryl.Fitz.Core` 1.0.0 package. The build SDK is exact so a newer patch
  cannot silently change SDK-injected dependencies underneath that locked graph. Package drift now
  fails in the restore step instead of surfacing only as a formatter failure. CI also packs the
  shipping packages, publishes a fresh external ASP.NET Core consumer with NativeAOT, and executes
  its HTTP and OpenAPI assertions.
- Domain-event serialization no longer builds intermediate JSON object trees on the current-schema
  path, projector and reactor passes reuse immutable per-pass state, and aggregate hydration
  pre-sizes its event-ID set. The optimized envelope writer can choose different legal JSON string
  escapes, but preserves the durable fields and values and reads envelopes written by the previous
  implementation.
- Portia diagnostics now require semantic evidence and say exactly what is wrong. `PORTIA025`
  ignores consumer methods that merely share Portia API names, `PORTIA012` recognizes referenced
  domain events used by the application, `PORTIA104` ignores filtered catches and paths that
  rethrow unexpected failures, and duplicate discriminator/unsupported-shape diagnostics identify
  both the source location and the concrete cause. The JSON metadata code fix creates a valid,
  collision-free context beside the missing type, and project Fix All adds every root in one edit.
- An idle server-sent-event stream emits keep-alive comments. A quiet stream is the normal state of
  an event source, and an idle connection is what proxies, load balancers and browsers reclaim, so a
  `text/event-stream` response that said nothing between events was being closed underneath the
  caller. `PortiaHttpOptions.ServerSentEventKeepAlive` sets the interval, or `null` disables it.
  Event framing no longer rewrites and splits the whole payload per item; a payload with no line
  break — the usual case — is written once.
- `PORTIA027` no longer depends on the order endpoint conventions are written in.
  `.WithTags("x").ExcludeFromDescription()` reported a duplicate operation ID that
  `.ExcludeFromDescription().WithTags("x")` did not, because only the call directly attached to the
  mapping was examined. The whole builder chain is now walked. An exclusion applied to a variable
  later is still not detected; the runtime document check remains the backstop.
- An idle Fitz queue consumer no longer throws a `TimeoutException` per poll. The notification
  backstop elapsing is the ordinary state of an idle queue, and waiting on it by catching a timeout
  meant one thrown exception every few seconds per consumer, forever.
- The test fixtures that need the Compose-managed Fitz broker say so when it is absent, instead of
  failing with a WebSocket EOF or an authentication error from inside the client. `CONTRIBUTING.md`
  now states the dependency and the broker's configuration.
- CI cancels superseded runs on a ref, bounds the job with a timeout, caches NuGet by lock file, and
  waits for the Fitz container instead of racing the first test against a broker that is still
  starting.

- Generated HTTP endpoints are described again. Mapping the handler as a `RequestDelegate` keeps
  `RequestDelegateFactory` out of a consumer's AOT build but adds no `MethodInfo`, and ApiExplorer
  describes only endpoints that carry one, so every Portia route had silently disappeared from
  `/openapi/v1.json`. The handler's metadata is now supplied explicitly, and both package smoke
  consumers assert the document names their mapping.
- `Prefer: respond-async` authorizes before it accepts. The queue pivot previously enqueued without
  consulting authorizers or `[RequiresPermission]`, so an unauthenticated caller received 202 and a
  durable queue write for any `ICallable`+`IQueuable` request, with the refusal arriving later as a
  dead letter. `IRequestBus.AuthorizeAsync` is the shared check; the worker still re-validates the
  carried actor token and authorizes again when it runs the request.
- Fitz route segments are ASCII and bounded. `char.IsLetterOrDigit` is Unicode-aware, so a Cyrillic
  "а" produced a route indistinguishable to a reader from its Latin counterpart while addressing
  something else — a confusable tenant realm.
- `JwtRequestActorValidator` no longer returns Microsoft.IdentityModel's own diagnostics to the
  caller; those name the configured issuer, audience, signing key and server clock, and the message
  travels into wire outcomes and logs. It also observes its cancellation token.
- A JSON request body no longer reserves memory for a `Content-Length` the caller never sends. The
  buffer hint is capped, and the read chunk is pooled rather than allocated per request.
- Partition and membership retries back off exponentially with jitter to a 30-second ceiling.
  A flat one-second delay retried an entire fleet in lockstep against a broker that had just failed.
- A queue reservation's renewal failure is published and read through `Volatile`, so acknowledging a
  reservation whose lease was already lost cannot miss it.
- Fitz queue workers require an application `IQueuedRequestTerminalHandler` and reject a positive
  `QueueRunnerOptions.TerminalAttempt` during startup, before connecting. Fitz 1.0 reports
  `QueueItem.AttemptUnavailable` for every queue delivery, so accepting the threshold left retryable
  failures in an unbounded redelivery loop that could never reach the configured attempt.
- All queue runners now validate an application-selected terminal handler in a disposable scope before
  transport enumeration and revalidate each delivery scope. Portia supplies no default policy that can
  silently acknowledge poison messages.
- Unsupported integer request-envelope versions are classified as retryable immediately after reading
  `version`, without interpreting fields owned by that unsupported format.
- Fleet partition and membership acquisition now fails fast on contention and uses Portia's bounded,
  jittered retry loop. Fitz serializes acquisitions per client, so waiting inside one contended acquire
  blocked every partition behind it and prevented healthy scale-out and takeover from converging.

### Changed

- Generated HTTP endpoints and the MCP Streamable HTTP endpoint refuse `POST`, `PUT`, `PATCH`, and
  `DELETE` requests that a browser reports as cross-origin (`Sec-Fetch-Site`, or without it an
  `Origin` that does not match the request host) with `403 application/problem+json` before
  binding, unless the application's ASP.NET Core CORS pipeline allows that origin for the endpoint.
  Portia records the decision the CORS service makes, so `UseCors("policy")`, `RequireCors`, the
  default policy, and `[DisableCors]` apply as configured. Requests without browser origin headers
  are unaffected. Browser applications served from another origin, including a subdomain, must now
  be allowed by a CORS policy.

- `MapPortiaGet`, `MapPortiaPost`, `MapPortiaPut`, `MapPortiaPatch`, `MapPortiaDelete`, and the
  streaming variants require `AddHttp()` and throw while mapping without it.

- Default HTTP body binding reads JSON only from requests that declare a JSON media type
  (`application/json` or a `+json` type). A `text/plain` or other non-JSON body, a form posted to a
  body with complex members, an empty body declaring a non-JSON type, or a body without a content
  type now returns `415 application/problem+json` instead of binding, and OpenAPI documents the 415
  response. Browsers send those bodies cross-site without a CORS preflight, so a page could forge a
  JSON request around antiforgery. Clients must send `Content-Type: application/json`; requests
  without a body are unaffected.

- Remove the combined `IAggregateRepository` contract and public `AggregateRepository`
  implementation. Inject `IAggregateReader`, `IAggregateWriter`, or `IAggregateExecutor` according
  to the capability a component needs; `AddPortia()` backs the reader and writer with the same
  scoped internal repository. Source and binaries that referenced either removed type must migrate
  and be recompiled.

- The hosted startup error for a missing `IPermissionEvaluator` now says "permission-protected request
  types" instead of "guarded request types", so it no longer suggests `IRequestGuard`.

- **Telemetry 2.0.0:** replace the unreleased request telemetry schema without compatibility
  aliases. Request activities now use `portia.request.name`, `portia.transport.name`, and
  `portia.outcome`; known Fitz operations additionally emit standard `messaging.system` and
  `messaging.operation.type`. `RequestInvocation` now requires an explicit parent-or-link trace
  relationship and may name its messaging system. The low-level activity helpers now take bounded
  request and transport facts, and `portia.request.delivery.count` records a typed final delivery
  outcome. RPC remains one parented trace; queue, notice, and schedule attempts are distinct linked
  roots. See [observability](docs/observability.md) for the replacement contract and log catalog.

- Replace `Cntryl.Fitz` with `Cntryl.Fitz.Core` 1.0.0 and update
  `Cntryl.Fitz.Abstractions` from 0.1.3 to 1.0.0, then
  update the Compose broker digest alongside them. Portia now consumes Fitz's unified
  `Cntryl.Fitz` namespace, `TimeSpan` duration API, memory-backed payloads, and
  `ScheduleDeliveryMode.Once` name. Public Portia signatures that expose Fitz types consequently
  use their 1.0 namespace identities.
- The OpenAPI document is composed once and served as rendered bytes. It was recomposed on every
  request — measured at 1.9 ms and 573 KiB of allocation per request for a five-endpoint
  application — on a route that needs no authorization, which made it an amplification anyone could
  reach. The same measurement after the change is 0.07 ms and 61 KiB, which is the cost of writing
  the response. Endpoints are fixed once the host starts, so the rendering is reused for the life of
  the process; it happens on first use rather than during startup, keeping the cost off the critical
  path of a host that never serves the document. A document that cannot be composed still fails
  every request. Media types and the 404 for an unknown document name are unchanged.
- **Telemetry:** every Portia duration histogram now advises explicit bucket boundaries. Without
  advice a collector applies its own defaults, which run from 5 to 10,000 and suit milliseconds;
  these instruments record seconds, so all ordinary measurements fell into the first bucket and no
  percentile was recoverable. Latency instruments use the seconds-valued boundaries OpenTelemetry's
  semantic conventions recommend, and `portia.processor.lag` uses a wider backlog scale. Existing
  dashboards built on the previous (unusable) distribution will change.
- Aggregates no longer retain committed history. An aggregate replays its whole stream and may be
  caught up in place for the life of the process, so holding every event it had seen grew the
  instance without bound; `Version` and `CommittedStreamPosition` already carry what the framework
  needs. `AggregateScenario.CommittedEvents` is replaced by `AggregateScenario.CommittedEventCount`.
- Dispatching a result-bearing request no longer allocates a closure per call to look up its cached
  pipeline plan, and Fitz envelopes are written through a buffer writer instead of being built and
  then copied. A request result is written straight into its envelope rather than through an
  intermediate `JsonElement` copy.
- `JsonRequestSerializer` rejects one request type registered under two discriminators instead of
  silently keeping whichever arrived last.

- Track the nullability-aware public API of every shipped assembly during ordinary builds, and add
  real-Fitz distributed workload-coordinator conformance coverage for exclusive ownership, stable
  reconciliation, revocation, and shutdown. Publishing now requires Unshipped APIs to be promoted.
- Make domain-event catalog incremental cache models structurally comparable without retaining
  Roslyn locations, while preserving diagnostic spans and partial-declaration deduplication.
- Make manual publishing rebuild, run the packed ASP.NET Core consumer, and pass the complete
  Compose-backed suite for the exact release checkout before any package is pushed. CI now uploads
  its Cobertura coverage output for inspection.
- Bound projector and reactor passes to 4,096 events by default, while immediately continuing
  progressing durable backlogs in fresh dependency-injection scopes.
- Make `portia.worker.failure` use the stable `runner` and `stage` dimensions; Fitz partition-stop
  timeouts now use structured log event ID 1101.
- Treat clean early Fitz read disposal as success and keep cross-record event-ID uniqueness at the
  aggregate hydration boundary instead of retaining full-stream reader state.
- Cache rendezvous owners across unchanged fleet reconciliation and read coordinator workload
  snapshots directly from the concurrent active registry so tenant churn cannot publish stale work.

### Added

- `PortiaFitzBuilder.UseKvCheckpoints(route)` registers `FitzKvCheckpointStore` as the application's
  durable `IProjectionCheckpointStore`, and `AddFitz` now publishes the shared connection's
  `IKvClient` so a repository deriving from `FitzKvProjectionStore` takes it as an ordinary
  constructor dependency instead of opening a second connection to the same broker. Reactor
  checkpoints remain an explicit selection rather than a default, and a second call naming a
  different route is rejected. See [projectors and reactors](docs/projectors-and-reactors.md).

- Queue terminal callbacks now receive `QueuedRequestTerminalReason`, distinguishing retry-limit,
  permanent-result, and actor-validation outcomes. `TerminalHandlerMissingException` faults a
  hosted runner before transport disposition when a terminal callback is unavailable.

- `IResumableTenantDirectory` and `ITenantDirectoryCursor` provide independent, in-process cursor
  progress across watch reconnects. `MultiTenantRunnerOptions` configures restart, shutdown, and
  per-tenant stop deadlines; `TenantStopTimeoutException` identifies cleanup that exceeds its
  shared deadline. The existing `MultiTenantRunner` constructor remains unchanged.

- Benchmarks now cover asynchronously yielding request behaviors, 10,000- and 100,000-event
  aggregate histories, and cold and warm HTTP member binding. The maintained performance and
  scaling guide records the machine, commands, results, supported capabilities, and operational
  boundaries.

### Changed

- Permanent handler results and actor-validation failures now take the queue terminal callback
  path regardless of the configured retry threshold. Retryable errors and unexpected exceptions
  still abandon below the threshold. Every terminal callback completes before the single
  acknowledgment, and both terminal setup and callback failures cross generic and Fitz hosted
  worker restart boundaries.

- Request pipeline continuations are single-use during their behavior invocation. Skipping one is
  valid; a second, concurrent losing, or retained late invocation throws `InvalidOperationException`.
  Dispatch shares one typed context across matching policies, behaviors, and the handler and uses
  cached shape-specific pipeline plans. Five-behavior allocation fell from 992 B to 216 B in the
  maintained same-session benchmark.

- `MultiTenantRunner` prefers a resumable directory cursor when available and bounds ordinary
  removal with one deadline shared by workload cancellation and the stop callback. Legacy tenant
  directories keep complete-snapshot plus watch behavior, and host shutdown retains its shared
  grace period.

- Hosted startup now rejects selected `[RequiresPermission]` handlers when the composed service
  graph has no `IPermissionEvaluator`, listing guarded request CLR types in stable order without
  instantiating a scoped evaluator. Direct non-host composition is unchanged.

- `PORTIA100` now recognizes known effect dependencies through canonical type, base-type, and
  interface metadata names. `PORTIA101` recognizes service-provider/scope dependencies and
  semantic `ActivatorUtilities` calls. Both warnings explicitly remain best-effort architecture
  heuristics rather than proofs of arbitrary application behavior.

- Aggregate hydration passes its populated event list directly into a span-backed validation and
  replay path, removing a redundant reference array while retaining whole-batch validation before
  application. HTTP binding weakly caches immutable member metadata and only the derived JSON
  options needed for property converter or number-handling overrides, isolated by application
  options identity.

- Hosted component workloads retain a healthy event notification subscription across successful
  passes while still creating a fresh dependency-injection scope for each pass. Notification
  failure recreates the subscription; a processor failure does not. A pattern that changes across
  scopes now faults as an invariant violation.

- Unary request dispatch with no pipeline behaviors skips construction of an unused delegate chain.
  Aggregate hydration validates event IDs in the aggregate's existing set instead of allocating a
  second one, and the repository no longer repeats identity, version, and audit validation already
  performed atomically by `Aggregate`. Runtime contracts and validation guarantees are unchanged.

- Analyzer guidance now distinguishes a batch handler on the wrong processor base (`PORTIA017`)
  from selecting both single and batch handling for one event (`PORTIA028`), and duplicate
  domain-event discriminator errors (`PORTIA023`) name both CLR types at the duplicate declaration.
  Architecture diagnostics now ship in the pure `Cntryl.Portia.Analyzers` package, separate from the
  workspace-dependent `Cntryl.Portia.CodeFixes` package. Its fixes for `PORTIA002` and `PORTIA005` add
  the missing `partial` modifier and support Fix All.
  The getting-started guide now covers GitHub Packages authentication, core concepts, and the
  compile-time versus startup-validation boundary.

- Component base types dropped their `Base` prefix: `Projector`, `Reactor`, `BatchProjector`,
  `BatchReactor`. `Aggregate` never carried one and these are the same kind of thing.

- `IReactorContext<TEvent>.Ev` is now `.Trigger`, and `DomainEventRecord.Ev` is now `.Event`. `Ev`
  was an abbreviation on the property reactor code touches most, against `IRequestContext`'s
  spelled-out `Request`. The interface member cannot be called `Event` — CA1716 reserves it on a
  virtual or interface member — so the typed one is named for its role instead.

- The pipeline continuation delegates are `RequestPipelineNext`, `RequestPipelineNext<TOut>`, and
  `StreamRequestPipelineNext<TOut>`, with the parameter named `continuation`. They are the rest of
  the pipeline, not siblings of `IRequestHandler` and `IStreamRequestHandler`.

- `IRequestAuthorizer<TRequest>.AuthorizeAsync` lost its `actor` parameter: the actor is
  `context.Actor`, and passing it twice gave one call two sources of truth for who is acting. `ct`
  also lost its default, matching `IRequestHandler`.

- `Cntryl.Portia.Testing` lives in the `Cntryl.Portia.Testing` namespace, along with `Cntryl.Portia.Fitz`'s
  `InMemoryRpcClient` and `InMemoryLeaseClient`. Test doubles and conformance suites no longer sit
  in an application's completion list beside the production contracts.

- `RequestDispatch.SendAsync` takes a `RequestDelivery` rather than six positional arguments, two
  of them adjacent nullables. `DeserializedRequest` carries the wire `Name` its envelope declared,
  and an adapter builds one value with `envelope.ToDelivery(invocation, clock)`. `IQueuedRequest`
  and `RequestNotification` gained an optional `Name` for adapters that resolve a discriminator.

- `PortiaTelemetry.RecordRunnerFault` takes a `RunnerFaultStage` rather than a reason string. The
  string was never logged — it only selected a stage, by substring match over its wording — so
  callers were building messages, some interpolating a tenant id, that were then discarded.

- `PortiaHttpPayloadTooLargeException` is `HttpPayloadTooLargeException`, matching
  `EventStreamConcurrencyException` and every other exception in the framework.

- `Result` and `Result<T>` annotate `IsSuccess` so `result.Error` in a failure branch needs no `!`.
  `Result<T>.Value` now returns `T`, not `T?`, so a non-nullable type argument stays non-nullable to
  consumers; `Result<string?>` still exposes `string?` and may legitimately succeed with null.
  Failed and uninitialized access keep their existing exceptions.

- `Uuid` implements `ISpanParsable<Uuid>`, `ISpanFormattable`, and `IComparable<Uuid>`, delegating
  parsing, standard formatting, and ordering to its wrapped `Guid`. Parameterless formatting,
  equality, JSON representation, and UUID generation semantics are unchanged.

- `Cntryl.Portia.AspNetCore` now depends directly on `Cntryl.Portia.DependencyInjection`. A consumer referencing
  only the HTTP package receives the registration APIs, generator/analyzer assets, and interceptor
  compiler configuration transitively.

- HTTP errors advertised as `application/problem+json` now contain RFC 9457 problem details
  (`type`, `title`, `status`, `detail`, and `instance`) instead of a Portia-only `message` object.
  Request errors additionally expose their retry classification through the `transient` problem
  extension and the `Portia-Transient` header. Bodyless 401 responses now send
  `WWW-Authenticate: Bearer` without exposing authorization failure details.

- Projection-store optimistic conflicts now derive from the public, adapter-neutral
  `ProjectionConcurrencyException`, and `ProjectionStoreConformance` enforces that contract.
  `FitzKvConcurrencyException` remains as an obsolete compatibility subtype, while current Fitz
  stores throw the shared type directly.

- `TerminalHandlerFailureException` is public, so applications can distinguish a queue terminal
  callback failure that faults `QueueRunner` and deliberately leaves its delivery unacknowledged.
  Both the standalone hosted runner and Fitz application worker propagate this terminal fault
  instead of treating it as a reconnectable transport-stream failure.

- `AddPortia()` now registers serialization startup validation even when `AddWorkers()` is not
  called. API-only hosts therefore validate the resolved JSON options, upcaster identities,
  duplicates, and transitions before accepting requests.

- Hosted projector and reactor failures now retry with exponential backoff from `PollInterval`,
  capped by `WorkloadOptions.MaximumFailureDelay` (one minute by default). After
  `FailureAttemptLimit` consecutive failures (ten by default), the worker faults with public
  `WorkloadFailureException` instead of silently rereading one poison event forever. A successful
  pass resets the failure count and delay; checkpoints still advance only through successful
  commits. Duplicate workload declarations compare these policy values and reject conflicts
  rather than silently retaining the first declaration.

- `EventStreamPattern.ForPattern` now rejects a resource when its area is absent instead of
  silently treating `stream://realm/*/resource` as a realm-scoped checkpoint.

- `MultiTenantRunner` passes the run cancellation token to tenant-stop callbacks during shutdown
  and bounds the wait with that token. Ordinary tenant removal still uses a non-cancelled token so
  application cleanup can finish.

- `IExecutionContext.Actor` still returns an independent copy per read — an authorizer's mutation
  must not reach the handler — but Portia no longer takes that copy for its own internal null
  checks and system-identity tests. A dispatch with three authorizers took five deep copies of the
  principal; it now takes only the ones application code asks for.

- Authorizers are split by stage once at registration rather than re-filtered per dispatch, and
  each stage name is rendered once rather than through `ToString().ToLowerInvariant()` per call.

- `IProjectorHandler`, `IBatchProjectorHandler`, `IReactorHandler`, `IBatchReactorHandler`, and
  `IReactorContext<TEvent>` constrain `TEvent` to `DomainEvent`, matching `Aggregate.On<TEvent>`;
  `IReactorHandler<string>` used to compile. The two batch interfaces are contravariant like their
  single-event counterparts.

- `RequestBus`'s two unary dispatch paths are written out rather than unified through four
  delegates. The streaming path could never use that unifier — a `yield return` cannot sit inside a
  `try` with a `catch` — so it covered two of three paths at the cost of a five-argument delegate
  at each, and the third duplicated the sequence anyway.

### Telemetry

- `request.type` carries each request's declared discriminator rather than its CLR type name:
  `greetings.create`, not `CreateGreeting`. A request with no discriminator — one never transported
  — still reports its type name. This is what the discriminator is for; the framework makes it a
  compile error to omit one on a transported request, then named spans after the class anyway, so
  renaming a class silently re-keyed every dashboard.

- The `component` tag on `portia.authorization.duration` names the authorizer. It reported
  `RequestAuthorizerRegistration\`2` — the generic registration wrapper — identically for every
  authorizer, so measurements from different policies could not be told apart.

- A tenant workload that faulted reported the `cleanup` stage, because its diagnostic text
  happened to contain the word "callback"; fleet membership faults reported `execution` for the
  same reason. Both now report the stage the calling code names.

- The units on `portia.workload.active`, `portia.worker.failure`, and `portia.worker.restart` are
  corrected from `{request}` to `{workload}`, `{failure}`, and `{restart}` respectively. Instrument
  names, dimensions, and telemetry version remain unchanged.

### Fixed

- `ConfigureWorker` rejected its own registrations. It compared the two callbacks to decide whether
  a repeat declaration conflicted, but a lambda that captures anything allocates a fresh delegate
  per call and never compares equal, so running shared application setup twice — the documented
  API-host-and-worker-host pattern — threw. The name is now the identity: the first declaration
  under a name wins, like every other builder method.

- An uninitialized `Result` returned from an authorizer named
  `Cntryl.Portia.RequestAuthorizerRegistration\`2` rather than the offending authorizer, defeating
  the point of naming it.

- `CreateEffectId` derived a persisted deduplication key from `WorkloadIdentity`'s generated
  `ToString`, so adding a property to that record could silently re-key every future effect. The
  explicit formatter now freezes the exact legacy field order and text. Every existing persisted
  effect UUID remains unchanged; this introduces neither new keys nor a migration.

- `Aggregate` reported "Concurrent aggregate emission, replay, or save is not supported" for a
  re-entrant emit — an `On<TEvent>` handler raising while applying — sending readers looking for a
  second thread that was never there. The message names both causes.

- `Aggregate` rescanned both pending-event lists on every raise to check event-ID uniqueness,
  making a command that raises n events cost O(n squared) for a question one hash set answers.

- `Aggregate`'s audit session stream used `Guid.NewGuid()` directly, bypassing `Uuid` and the
  injectable metadata factory, so it was the one aggregate identity a test could not control.

- A fired durable schedule delivered with a trusted system actor reported `fitz.schedule` while
  every other path reported the invocation's own name, so the transport label depended on which
  authentication path the delivery took. Both paths now read it from the invocation.
- `PortiaWorkloadService` stopped passing an `ILogger<MultiTenantRunner>` when it moved to
  explicit constructor injection, silencing tenant-directory and tenant-start faults for any host
  without an `ActivitySource` listener. The logger is injected and passed through again.
- A pipeline behavior selected by scope but unable to serve the dispatched request's shape — a
  no-result behavior reached through a result-bearing dispatch of a request implementing both —
  threw `InvalidCastException` from inside the bus. Such a behavior is now skipped.
- `PORTIA015` did not cover pipeline behaviors, so a behavior declared in an unsupported shape got
  no diagnostic. Every generator now reads one shared list of component roles.

### Added

- `EventStoreConformance` in `Cntryl.Portia.Testing`: append ordering, contiguous resource offsets,
  offset resumption, pattern-read coverage, and the requirement that a stale append throw
  `EventStreamConcurrencyException` and write nothing.
- Practice diagnostics, all warnings: `PORTIA100` (a projector must not take a dependency that can
  cause an effect), `PORTIA101` (a component must not resolve services from the container),
  `PORTIA102` (an aggregate must not depend on a service), `PORTIA103` (one type, one request
  handler), `PORTIA104` (an unexpected failure stays an exception rather than becoming a failed
  `Result`).

### Changed

- `RequestDeliveryScopes.Fixed` and `FixedQueue` return a new scope per call, matching the port's
  "one independently disposable scope per delivery" contract instead of relying on disposal being
  a no-op.
- Applicable authorizers and behaviors are computed once per request type and cached, rather than
  re-filtered and re-allocated on every dispatch.
- Workload hosting asks a descriptor whether it supports rebuild generations instead of testing
  its type, and Fitz worker definitions build their own runners instead of being switched on.
## 0.2.0

- Replaced projection scope offsets with backend-owned `EventCursor` values and structural checkpoint patterns.
- Required stable, explicit IDs when registering projector and reactor workloads.
- Replaced the closed request-transport enum with stable, extensible transport IDs discovered from
  annotated marker interfaces, while preserving the built-in callable, queue, notice, and schedule
  capabilities.
- Made HTTP/OpenAPI activation explicit through `AddHttp()` and `MapPortiaOpenApi()`, removed
  ambient `WebApplication` interception, stopped replacing ASP.NET Core's global JSON options, and
  moved HTTP binding generation into the ASP.NET Core adapter package.
- Fitz queue consumers reserve one item at a time, validate durable-attempt support inside
  `QueueRunner`, and reject undeclared inbound transport capabilities before dispatch.
- Projector and reactor pass limits now complete an already-started atomic batch before yielding.
- Fitz projection batches now reject stale checkpoints inside the read/write transaction.
- Fitz checkpoints now use a versioned UTF-8 representation while continuing to read the 0.1.x
  eight-byte unsigned big-endian offset format.

## 0.1.0

- Initial public release of the request pipeline, event sourcing, projection/reactor runtime, Fitz,
  HTTP, telemetry, JWT, testing, analyzer, and generator packages.
