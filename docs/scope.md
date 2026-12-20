# Scope

This page records Portia's current boundaries and its decisions for later releases.

- Portia's own runtime code avoids reflection: JSON uses source-generated contexts and
  component registration uses compile-time generated descriptors. Runtime packages set
  `IsAotCompatible=true` and run the resulting AOT/trim analyzers. CI publishes and executes an
  external, packed ASP.NET Core consumer as a native `linux-x64` executable with
  `PublishAot=true`. This proves the supported Portia path, while an application's own
  serializers, converters, generated contexts, and other dependencies remain that application's
  responsibility.
- The pinned Cntryl.Fitz packages advertise `IsAotCompatible`; NativeAOT compatibility for an
  application that uses `Cntryl.Portia.Fitz` still depends on its own serializers, converters, and other
  dependencies.
- Portia and Fitz do not impose a KV key schema. Applications that use `Cntryl.LexKey` can pass its
  allocation-free `LexKey.AsMemory()` view directly to Fitz; neither Portia nor Fitz takes an
  unnecessary dependency on the encoding package.
- Aggregate snapshotting is not supported and is not planned. Aggregates are expected to stay
  bounded enough to rehydrate directly from their event streams. Prefix truncation is also
  unsupported: readers must continue to expose original contiguous physical offsets.
- Atomic event-store writes cover one aggregate stream. Portia has no multi-stream transaction or
  transactional request outbox; cross-aggregate work uses at-least-once events and reactors.
- Reactor effects are at-least-once by design. Applications must make their reaction effects
  idempotent.
- Each queue runner reserves and dispatches one delivery at a time, acknowledging successful work
  and leaving failed work unacknowledged for its transport. The Fitz adapter releases abandoned
  deliveries through native NACK with `QueueRunnerOptions.RetryDelay`, falling back to reservation
  expiry for the default delay when unsupported. An explicit retry delay requires provider support.
  Publication supports initial delay and per-message TTL through
  `EnqueueWithOptionsAsync` and `RequestQueueOptions`; TTL includes that initial delay.
  Portia scales queue throughput through
  additional processes and routes; it does not provide in-process prefetch or parallel-delivery
  controls. Persistence is provider-owned: Fitz queues persist in the background, and enqueue
  or acknowledgment responses do not guarantee crash recovery. Required work needs durable
  application intent and recovery; consumers must tolerate duplicates. See the upstream
  [Fitz queue persistence contract](fitz.md#queue-acceptance-and-crash-recovery).
- HTTP request bodies are fully buffered and bounded to 10 MiB by default. Default binding accepts
  object JSON or, for scalar-only bodies, a URL-encoded or multipart form (when antiforgery is
  registered or disabled for the endpoint), and binds no file parts. Binary bodies need an `OnBind`
  binder that declares them with `Accepts`. Streaming request bodies are not supported: every body
  Portia reads, declared custom bodies included, is buffered before binding.
- Portia never skips a poison projection or reaction event. Hosted passes retry with bounded
  exponential backoff and then fault the worker, leaving the last successful checkpoint intact.
- `Cntryl.Portia.Cassie` supplies `CassieProjectionStore` over `Cntryl.Cassie` for native
  SQL model/checkpoint transactions, conditional checkpoint updates, isolated rebuild identities,
  and shared DI registration. Real Fitz/Cassie integration tests exercise the public projection
  conformance suite and hosted retries. Automatic promotion, freshness fences, crash/restart
  durability, and graph/time-series/vector visibility are separate gates; see the
  [Cassie guide](cassie-projections.md).
- Durable event persistence is bundled for Fitz only. `Cntryl.Portia.Fitz` supplies `FitzEventStore`,
  `FitzKvProjectionStore` — an abstract base the application's store adapter derives from in its
  Adapters project behind a port, so its projection writes share the transaction Portia commits the
  checkpoint in — and
  `FitzKvCheckpointStore` for reactor progress, selected with `UseKvCheckpoints`. See
  [projectors and reactors](projectors-and-reactors.md) for the wiring.
- Read-model storage is an open userland boundary, not restricted to Fitz or a first-party engine.
  An application repository can use PostgreSQL, Snowflake, SQL Server, Redis, or another backend's
  native client and implement `IProjectionStore`/`IProjectionBatch`; it needs no custom Portia
  runner or generic storage DSL. If the backend cannot atomically commit model changes and the
  checkpoint, integrate it as an at-least-once reactor effect instead of weakening the projector
  contract.
- Portia does not currently ship PostgreSQL, Snowflake, SQL Server, Redis, or other general-purpose
  durable persistence adapters.
  `Cntryl.Portia.Testing` supplies backend-neutral projection and optional reaction deduplication
  conformance suites so application implementations can prove the required invariants for any
  other backend.
- Portia's MCP integration exposes explicitly selected unary `IRequest`/`IRequest<T>` and
  `ICallable` requests as tools, and explicitly bound `IRequest<T>`/`ICallable` requests as resources
  and prompts over Streamable HTTP or stdio. Every invocation enters the shared application bus;
  resource/prompt visibility also protects discovery and guessed lookups. Sampling, elicitation,
  streaming tools, durable tasks, and queue/schedule control surfaces remain unsupported.

## Request transport decisions

The target request transports are an authorized queue and a schedule trigger that hands off work
to that queue. The transition uses the breaking releases tracked in #582. Existing deployments
continue to use their configured transports until they migrate.

| Transport | Target | Execution and recovery boundary |
| --- | --- | --- |
| Queue | Keep typed queue submission and execution. | Bind the tenant and concrete route to the request, validate the carried identity on each delivery, and authorize execution through `IRequestBus`. Acknowledge completed work under its reservation. Retries preserve the logical operation identity. Fitz can lose accepted work during a broker crash. The application owns idempotency and durable recovery. [Queue delivery](fitz.md#queue-acceptance-and-crash-recovery) |
| Schedule | Merge request execution into the queue path for single-recipient triggers. | Validate the stored scheduled actor and fired route before one bounded queue handoff. Preserve request metadata and let the queue path validate its own credential and authorize execution. A live firing can be missed before acceptance. A successful handoff establishes queue acceptance with Fitz's existing best-effort crash contract. [Schedule handoff](fitz.md#hand-off-single-schedule-firings-to-a-queue) |
| Request notice | Retire the generic live request transport after migration. | Current notices can fan out and dispatch through the bus, with no delivery settlement or replay. Use native notices for optional signals or explicitly addressed queues for independently handled work. Internal event wakeups continue to recover from the durable source. [Fitz notifications](design-decisions.md#fitz-notifications-are-wakeups) |
| Application RPC | Retire the generic Fitz request/reply transport after migration. | HTTP supplies a typed request/reply path with its own authentication and the same bus authorization. A lost reply can leave an operation's outcome unknown, so a migration must preserve the original operation identity and reconciliation. [Request identities](request-identities.md) |

Processor-status RPC continues under the operations port. Bind each request to its exact
workload and tenant, authenticate the operator, and apply the configured role and scoped read
policy on both the shard-owner and durable-reader paths. A denied read is terminal. The
authenticated durable reader covers owner movement and availability failures. [Operator access](operations.md#operator-access)

The Accounts sample disables Fitz request workers. Repository coverage for these transports lives
in the provider tests. The deployment in #541 reported lost live schedule firings under pressure.
#551 and #552 show the subsequent requirements for single-recipient handoff, bounded admission,
and independent queue authorization. Usage of the generic RPC, notice, and direct or broadcast
schedule paths outside this repository remains unknown.

Before removing a transport, inventory its registered routes and durable schedule definitions,
confirm a migration with known consumers, and run a reference scenario for each retained transport
against Fitz. The queue reference covers rejection, release, expiry, and the application's
reconciliation after lost acknowledgment. The schedule reference covers bounded handoff, identity
preservation, and a missed firing before acceptance. Treat replacement of a stored definition as
an explicit operation. Use its concrete route and verify that the replacement takes effect.
When changing routes, stop the old schedule and account for any firing already in progress
before enabling the replacement. Exercise a migration where the outgoing schedule has already
issued a firing, and reconcile it under the original logical identity.

The migration work is tracked in [scheduled request execution](https://github.com/cntryl/portia/issues/604),
[request notices](https://github.com/cntryl/portia/issues/605), and
[application RPC](https://github.com/cntryl/portia/issues/606).

## Optional deployment integrations

Move each of these families to a separately released integration repository in **001.000**.
The repository dependency audit found no runtime dependency from Portia's core packages.
The names below describe packages and consumers present in this repository. External use
requires a separate inventory before moving the packages.

| Family | Repository users and dependency boundary | Decision |
| --- | --- | --- |
| Communications (SES, Azure Communication Services, Twilio) | Provider test projects and the testing package's mail and SMS fakes. Providers use internal correlation helpers in their own abstractions assembly and public Portia primitives. | Move the provider packages, their contracts, tests and matching fakes together. The application continues to own send IDs, retry, and delivery outcome tracking. |
| Object storage (S3, Azure Blob, GCS) | Provider tests and the testing package's object storage fake. Providers use their abstraction assembly's internal rules; their Portia dependency is through public primitives. | Move the object-storage providers, contracts, tests and fake together. Preserve tenant isolation and the supported native upload and download operations. |
| Data protection (including AWS) | Shop sample and the packed consumer, plus integration tests. The family shares internal key-management helpers among its own assemblies and uses the Secrets AWS adapter. | Move its contracts, runtime and AWS adapter together. Preserve interoperability, existing key ownership and recovery. Qualify the Shop path and keep supported protected data readable. |
| Secrets (AWS) | The AWS data-protection adapter and provider tests. The Secrets AWS adapter depends on the public Secrets interface. | Move both packages with their tests and coordinate their release with the data-protection adapter. |
| JWT request actor validation | Request and OpenTelemetry tests. The adapter implements Portia's public actor validation contract. | Move the optional validator and its tests. Keep the actor-validation contract in Portia and preserve issuer, audience, lifetime, service identity, and telemetry behavior. |

The testing package's external-service fakes should follow their corresponding contracts.
The provider moves must preserve published package identity where feasible, document package
ownership and version compatibility, and test packed consumers before the core release drops
the implementations. Restore and run a packed consumer for each family against the companion
feed and the selected Portia version. Restore the packed core and testing consumers without
the companion feed to confirm their transitive packages contain no adapter SDKs. Cloud SDK
upgrades can then follow each integration's release cadence.

## Processor operations

Portia keeps processor execution evidence, scoped observation, and fenced actions over
progress and replay. The operator application or an optional package owns approvals and
administrative workflows. The transition preserves existing authorization, unknown outcomes,
stable reactor effect identities, and authoritative native checkpoints.
[Operations primitives](operations-primitive-design.md)

See [design decisions](design-decisions.md) for the reasoning and enforcement behind these
boundaries. See [performance and scaling](performance-and-scaling.md) for measured hot paths,
operational limits, and the runtime scaling model. The accepted Fitz-Portia-Cassie layering and
open read-model boundary are fixed in [platform vision](platform-vision.md).
