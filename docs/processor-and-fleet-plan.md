# Implementation plan for checkpoint-only processors and lease-only fleets

**Reviewed plan** · Targets [Portia main at `c23547af`](https://github.com/cntryl/portia/tree/c23547af1a68b96cd5cee74a447a0c5048a1cdfc) (0.26.1). Breaking changes and the replay and retry tradeoffs below are accepted. No migration or backward compatibility work is planned.

## Decisions

A replacement worker needs a fresh shard grant, the application’s workload declarations, and the last committed checkpoint. It must be able to start without any record of a previous worker, processor attempt, or operator decision.

1. **Delete the operational journal.** Remove the feature and its public surface, including the admin package. Do not add a replacement log or repair queue.
2. **Use Fitz Lease alone for fleet management.** Membership, placement, renewal, revocation, takeover, and owner lookup must make zero KV, queue, or stream calls, including reads, failed attempts, and cleanup. Compute admission locally. No replacement protocol for peer hints.
3. **Keep progress with its owner.** Projectors commit the model and checkpoint in one repository transaction. Reactors conditionally advance their checkpoint after a successful batch. Application participants own effect deduplication, delivery tracking, and resolution of unknown outcomes.

| Responsibility | Authority | Reconstructed after a restart |
| --- | --- | --- |
| Which workloads exist | Application registrations and tenant directory | Global names and active tenant identities |
| Who may execute them | Live membership and shard leases | Placement, followed by fresh grants |
| What runs next | Local scheduler and admission | Reschedule eligible work, reset retry counts and delays |
| Where to resume | Projector repository or reactor checkpoint store | Cursor, generation and applicable source evidence |
| Whether a business action succeeded | Participant’s committed outcome | Application state, using stable business and effect identities |

Application event streams, queue deliveries, tenant directory snapshots, model storage, and KV checkpoints remain supported. The coordinator receives workload identities. It never opens those stores to decide placement. Source wakeups and read-only status RPC stay outside coordination. No changes to Fitz queue acceptance, aggregate commit durability, or authorization for business commands.

## Execution and failure contract

An admitted pass binds the workload in a fresh scope, loads authoritative progress, validates applicable source evidence, executes bounded batches, and releases the scope and permit. The scheduler then continues, waits for work, defers for retry, or stops. There is no second ownership acquisition or attempt confirmation.

| Event | Required behavior |
| --- | --- |
| Empty pass | No journal or checkpoint write. Preserve native version preparation and activation where required. |
| Successful batch | One logical progress commit, including any required source evidence. A filtered page containing only unrelated events may advance verified source progress without invoking a handler. |
| Handler returns a failure or throws before commit | Stop dispatch and dispose the uncommitted projection transaction. A reactor that handles one event at a time saves progress up to the failed event. Otherwise the failed batch’s checkpoint stays unchanged. Earlier commits stand. A recorded business refusal can count as successful processing once the required resolution is durable. |
| Transient failure | Return capacity before backoff. Retain the failure count in the assignment, reload progress in a new scope, and reset the count on a successful pass. |
| Permanent failure or exhausted budget | Preserve standalone behavior. Fitz shard dispatch suspends the affected assignment and reports the failure while peers continue. Single-process execution propagates the terminal workload failure. Keep fatal exceptions, bootstrap failures, and newer-schema waits distinct. |
| Worker stops or loses ownership | Cancel work and drain within the existing bound. The next owner may retry a previously suspended workload automatically. A confirmed lease loss requires a fresh grant. Local failure state disappears. |
| Commit response lost or cleanup fails | Preserve the initiating diagnostic and any secondary cleanup failure. Report uncertainty where applicable. Reload authoritative progress before invoking again. Never rewind a confirmed commit. |
| Reactor effects happened before a failed or interrupted commit | Replay from the durable cursor can repeat effects, including earlier effects after later ones. Keep stable effect IDs. Reconcile unknown outcomes with the participant. |
| Broker restarts | Rebuild membership. Resume from surviving progress. Buffered commits can rewind. Even a synchronous reactor checkpoint cannot make an external call atomic with progress. |

**Batching decision.** Retain current standalone batch semantics. Remove journal-driven isolation and exact replay of a recorded batch. When a single-event handler fails or the worker is asked to stop, save the events already handled in the same pass, so only the unfinished event repeats ([#791](https://github.com/cntryl/portia/issues/791)). A crash can still replay the batch. Use `MaxBatchSize = 1` when that replay would be unsafe. A batch handler keeps a whole batch as its unit.

## Implementation sequence

Use `c23547af` as the comparison baseline. Each numbered change should build and pass its affected tests independently. Update the public API declarations and consumers with the change that affects them. Write each behavior test first, confirm the expected failure, then implement. Use xUnit with Arrange, Act and Assert. Capture expected exceptions in Act with `Record.Exception` or `Record.ExceptionAsync`. Keep tests and benchmarks in C#.

### 1. Preserve behavior and record the baseline

- Record idle, startup, rebalance, and successful-batch calls by purpose before deleting fixtures. Run the existing journal-enabled path and the existing standalone path with the same workload, batch limits, and progress durability. Keep the results outside the shipping code.
- Port the useful scenarios in `OperationalValidationAuthorityTests`, `OperationalProjectionTests`, `OperationalExecutionTests`, and `OperationalReactorBatchingTests` to standalone runner and hosted tests. Reuse existing coverage where present. Replace journal assertions with committed model rows, reactor cursors, source checks, invocation order, and participant outcomes.
- Keep the order/inventory race. Advisory availability followed by a committed refusal must leave the order pending until the rejection is recorded. Verify lost replies, authorization failure, replay, stable effect IDs, and bounded histories per owner. A processing failure never decides the business outcome.
- Capture current `ConstrainedFleetIntegrationTests` and `LargeApplicationFleetIntegrationTests` results, including failures. The large fixture fixes 280 projectors, 490 reactors and three workers on local Fitz. Parameterize counts in `LargeApplication`, `Program.LargeFleet.cs` and the test together. Keep the original case and vary counts for the scale comparison below. Change the progress assertions in step 3.

**Exit check.** The standalone tests pass on the baseline. Use the client instrumentation described in step 2 to verify that the baseline detects KV hint exchange. Confirm that the processor fixture detects journal writes. A missing counter or an idle fixture cannot count as a zero.

### 2. Remove persistent fleet coordination

- In `PortiaFitzBuilder.RegisterCoordinator`, resolve `FleetRunOptions` in the service factory after configuration completes. Supply `FitzWorkloadCoordinator` with the coordination client’s `ILeaseClient` and settings. Remove its access to the full connection and builder. Keep request-only hosts and custom coordinators independent of fleet configuration. Preserve the missing-fleet startup guard in `FitzApplicationWorkers` for hosted Fitz workloads. Keep owned and borrowed connection lifecycle in hosting. Retain shared and dedicated client modes and the existing lease-based `FitzProcessorOwnerProbe`.
- In `FitzFleetMembership`, invoke the inventory callback directly inside the membership lease. Remove `FitzAdmissionHints`, `AdmissionHint`, its Fitz JSON metadata, `FleetRunOptions.ShareAdmissionHints`, and the read/write/cleanup path for `portia-admission`. Delete peer-only fields, alignment code and status data in `WorkerAdmission` and `ProcessorAdmissionStatus`. Remove the `hint_failure` metric outcome and replace hint-driven setup in `WorkerAdmissionTests` and `FitzScheduleQueueHandoffTests` with local limits.
- Preserve deterministic tenant-affine sharding, existing routes, acquisition bounds, settling, takeover grace, and lease renewal during bounded drain. An unavailable inventory pauses new assignments. Confirmed loss cancels the assignment. Retain local worker and provider ceilings, host pressure protection, fair scheduling and explicit busy responses. The shared `operations` admission budget also serves reactor saves and schedule firings. Keep that protection.
- Extend `FitzCoordinationConnectionTests`, `FitzFleetMembershipTests`, and `FitzBrokerFleetIntegrationTests`. Drive the registered coordinator with fixed identities, no-op callbacks and local admission active. Disable request workers. Invoke `FitzProcessorOwnerProbe` directly. A full status query also reads application progress.
- Exercise shared, owned dedicated and supplied dedicated connections. Attach a per-client recording tracer through `ClientConfig.Observability` on **both** clients. The current hint path runs on the application client. Count operations at span start. Use separate denied controls for KV, queue and stream calls to prove each is detected. Require independent broker evidence if a client hook misses a control. A successful callback alone cannot detect swallowed failures.

**Exit check.** On an isolated broker, grant only lease access for the fleet fixture. Verify join, renewal, rebalance, loss, rejoin, owner queries and shutdown. Assert actual grants and callbacks and zero KV, queue, and stream attempts. Restart the broker and require a fresh grant. Run coordinator conformance and admission tests.

### 3. Remove journal clients and operator workflows

- Use the default buffered `UseKvCheckpoints(route)` in fleet fixtures, because a lost checkpoint is only a replay. Use `KvDurability.Sync` in the crash fixtures that assert an exact checkpoint after the broker is recreated. Keep existing checkpoint identities. Projector-only hosts use their native repository.
- Keep the cursor and tail comparison in `TestProcessorFence`. Replace only its optional historical failure lookup with available local execution evidence. In `ConstrainedFleetIntegrationTests` and `LargeApplicationFleetIntegrationTests`, use native checkpoint and model reads. Derive moved shards from lease inventory and prove progress with new events. Replace stale journal writes with stale conditional reactor saves and stale projector transactions. Retain the independent receiver’s deduplicated effect assertions.
- Gate the normal conditional save in `Program.MixedAcknowledgement.cs`. Test a kill before the save and after commit before the reply, including broker recreation. The gate hides `IReactionCheckpointSourceStore`, so test source evidence separately with the real store. Alternate the current worker’s `filtered` and `full` modes in both handoff orders in `FitzFilteringHandoffTests`. Remove the old-version skip conditions, `PORTIA_MIXED_BASELINE_WORKER` dependency, journal-specific cases and obsolete test commands in `CONTRIBUTING.md`. Keep shared container helpers and linked test sources.
- Remove admin MCP discovery, HTTP approval endpoints and the `Cntryl.Portia.Operations.AspNetCore` project, solution entry, project/package references, friend declarations, analyzer package lists and admin tests. Retain the ordinary MCP NativeAOT consumer and its application tools.
- Retire journal-only benchmark modes, `--operations` and the journal branch in the pattern-scale fixture, fleet launcher and durability checks. Keep ordinary stale-write checks and Accounts benchmarks.

**Exit check.** Fleet, crash and smoke hosts run without the journal. Only tests targeting the pending deletion still use it. Ordinary MCP, HTTP, checkpoint and scale fixtures still run. Adapt or remove each test before deleting the production type it consumes.

### 4. Simplify operator status and remove journal diagnostics

- Keep `GetProcessorStatus`, `IProcessorStatusClient`, `ProcessorKinds`, `SystemOperatorAuthorization`, and `ProcessorStatusRegistration`. Remove historical failure, attempt, repair, journal observation and journal handoff fields from `ProcessorStatus` and related records. Keep safe live failure reason, stage, delay, count, and next action on `Execution`. Update JSON metadata, RPC consumers, and status tests together.
- In `ProcessorStatusHandler`, drop the journal read and recovery inference. Distinguish a confirmed absent owner from an unavailable probe. Preserve confirmed progress on a source error. Keep caller cancellation and the independent reader fallback. Recalculate `ProcessorStatusTimeouts.OwnerResponse` for three two-second probes plus one second for the response.
- Retain the built-in authenticated actor, configured system role, and tenant validation in `ProcessorStatusAuthorizer`. Remove its `IOperationalAuthorizer` dependency. Register additional `IRequestAuthorizer<GetProcessorStatus>` policies via `AddRequestAuthorizer` at `AuthorizationStage.ResourceAccess` on both the worker and independent reader. Prove that the built-in interface-based principal check runs first regardless of registration order. An actor missing the role must never reach application policy. Deny a wrong-tenant operator before reading progress on either host. Denials must never trigger reader fallback.
- Remove the local `ObserveJournalWait` function in `PortiaWorkloadService` and its callback wiring, wait logging, and `IWorkloadHandoffOptions` in the same change as `ProcessorRuntimeStatus.SetJournalWait`, synthetic handoff fields, and readiness counters. Update `WorkloadJournalAcquisitionTests`, `ProcessorStatusTests`, and `PortiaProbeTests` together. Keep real lease timeout handling, bootstrap and schedule status, processor spans, admission, lag and safe failure logs.

**Exit check.** Local, owner RPC, and independent reader tests cover allowed and denied global and tenant requests, unauthenticated role claims, missing role configuration, partial observations, cancellation, and absent owners. A stopped worker leaves no historical attempt or repair data in status.

### 5. Delete the journal and collapse the execution paths

- Remove journal configuration, acquisition, backoff, retention, recovery, and finalization from `PortiaWorkloadService`, `WorkloadPass`, and `WorkloadPassTransition`. Remove journal dispositions and parameters. Port `RetryAuditTests` and `WorkloadPassAdmissionTests` to ordinary passes. Retain fresh scopes, admission release, notification cleanup, retry accounting and schema waits.
- Remove session overloads and branches from `ReactorRunner`, `ProjectorRunner`, and both registrations. Update the calls in `ReactorScenario`, `ProjectorScenario`, tests and benchmarks in the same change. Always require a conditional reactor store. Keep filtered checkpoint source evidence, native commit diagnostics, generation fencing, and version activation. A stale expected cursor must fail after a successor advances. Lease ownership alone cannot fence an external call.
- Generate direct typed handler calls in `ProjectorReactorEventDispatcherGenerator`. Remove `ProcessingObservation` and its ambient hooks in `RequestBus`, `AggregateRepository` and `FitzEventStore`. Drop topology-only subscription descriptions while keeping event types and dispatch order. Update manual dispatch registrations in benchmarks and tests. Preserve authorization, system principals, causation, correlation and effect identity.
- Delete `UseOperations`, `OperationalSession`, store interfaces and implementations, operational contracts, topology, repair services, block delivery, journal codecs, indexes, retention, in-memory fakes, and dedicated telemetry. Remove obsolete journal test fixtures. Move the shared classification logic in `FitzOperationalTransientFailures` into `FitzTransientExceptionClassifier`. Retain safe exception types and validated provider codes in ordinary worker logging. Remove journal-specific exception branches from `ProcessorFailureException`.
- Update API declarations, packing, test and smoke projects, CI and docs. Replace the operations guide with checkpoint recovery and live diagnosis. Update the design decisions, worker execution design, Fitz setup, performance and observability pages. Keep historical release notes intact.

**Exit check.** No shipping code registers, reads, writes, scans or cleans journal or admission-hint records. No admin package or compatibility APIs remain. Public API and generated-code checks pass. Both runners have one execution path with the progress and failure semantics above.

## Verification and release evidence

| Check | Required observation |
| --- | --- |
| Fleet isolation | A coordination-only run observes lease activity and zero KV, queue or stream attempts on either connection. Count denied requests too. Validate the observer using a separate positive control for each domain. |
| Processor cost | Zero journal and scope index operations on startup, idle, success, retry and failure. Count one native commit or conditional save per successful steady-state batch. Separate source evidence, version preparation, application effects, and operator probes. |
| Fencing and recovery | Pause a worker, revoke its shard, advance with a successor and reject both stale write types. Test failure before commit, a lost acknowledgement after commit, cleanup failure, missing or changed source evidence, cancellation, and dropped wakeups. |
| Failure isolation | A failed workload releases its permit. Other workloads continue. After reassignment the failed workload resumes at committed progress. Test newer-schema waits separately and preserve fatal error propagation. |
| Local scale | Compare 200 and 800 processors in one scope with one and three workers at 0.5 CPU and 512 MiB each. Use empty storage and identical broker settings. Verify every model and cursor at startup and after new arrivals. Reject missing progress, unexpected restarts and OOM kills. |
| Cloud scale | Run the same matrix separately on cloud-backed Fitz using the workload from [#793](https://github.com/cntryl/portia/issues/793). Measure time to verified progress, domain calls, synchronous commits by purpose, peak memory, restarts and takeover time for each storage mode. Compare like configurations. |
| Packaging | Run solution builds, public API analyzers, affected unit and integration suites, Accounts recovery, packed consumers and NativeAOT smoke checks. Verify ordinary HTTP and MCP surfaces remain usable. |

Use the [repository test groups](../CONTRIBUTING.md#provider-and-host-tests) for `BrokerIntegration`, `CassieIntegration`, `DurabilityIntegration`, and `FleetQualification`. Keep the existing constrained 3-, 6-, and 9-worker coverage and large application case. Run the following checks from the candidate root along with the provider groups.

```sh
dotnet build Portia.slnx -c Release
dotnet test --solution Portia.slnx -c Release \
  --filter-not-trait Category=BrokerIntegration --filter-not-trait Category=StorageIntegration \
  --filter-not-trait Category=CassieIntegration --filter-not-trait Category=DurabilityIntegration \
  --filter-not-trait Category=FleetQualification
dotnet test --solution example/Account.slnx -c Release --filter-not-trait Category=DockerIntegration
dotnet test --project test/Portia.Tests -c Release --filter-trait Category=FleetQualification --output Detailed
```

Record the tested revisions, SDK and broker image, exact test counts, failed or skipped cases and measured results. Keep comparisons under matching provider durability and resource settings. An unrun cloud or recovery case remains unverified.
