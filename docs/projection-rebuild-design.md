# Versioned projection rebuilds

Versioned projection rebuilds start with Cassie and a Fitz area or realm source with native
pattern metadata. Changing a registered projection version builds its new schema from committed
events. During replay, a query for the new schema receives a retryable unavailable result. The
previous generation can serve hosts that understand its schema until activation.
[Portia #406](https://github.com/cntryl/portia/issues/406)

Portia already runs work against an independent checkpoint when given a rebuild ID. Cassie
commits the rows and checkpoint together. The application can manually select a generation today.
Automatic activation adds application-owned schema preparation, a durable activation record, and
query routing for the requested version. [Projection storage contract](projectors-and-reactors.md#storage-implementations) ·
[Cassie projection contract](cassie-projections.md#supported-boundary)

## Registration and ownership

Register one stable projection name, its desired version, its source pattern and scope, and
an application-owned schema and repository binding for that version. Set
`options.Processing = options.Processing with { Version = AccountsVersion }` in
`AddProjector`. Pass the same version, a stable physical binding name, and an idempotent schema
preparation callback to the versioned `CassieProjectionRepository` constructor. Keep the
workload name across deployments. Portia derives the checkpoint generation from the declared
version and claims each physical binding for one generation. The application supplies the
physical table names, DDL, and queries. Give each version its own tables and keep shared
reference tables outside the lifecycle.

Open a ready read using `OpenVersionedReadAsync(pattern, ct)` and propagate its unavailable
result. Use `GetVersionedProjectionKey(pattern)` in application query predicates and
`CurrentProjectionKey` in writes. Tenants can share the physical tables with independent
keys, readiness records, and checkpoints. Readiness makes the schema safe to query. Use the
normal projection freshness contract when the caller also needs a sufficiently recent result.

The workload coordinator schedules candidate work. Cassie persists one schema preparation
receipt per physical binding and version, and tracks replay and activation
separately for each bound source and tenant. Tenant workloads that share generation tables wait
on the same preparation receipt and keep independent checkpoints and row scopes. The rollout
replaces old workers so they surrender their workload ownership. Old readers can still use the
prior generation while its state lags.

Cassie checks the requested generation and owner fence in the same transaction as the changed
rows and checkpoint. A replacement advances the fence before replay. The previous worker loses
authority for its staged writes and activation. Only increasing version requests can replace
the current candidate. To return to an earlier schema shape, register it under a newer version.

## Prepare, replay, and activate

| Stage | Durable evidence | What a caller sees |
| --- | --- | --- |
| Preparing | The requested generation and its expected binding are recorded. The application creates its generation-specific objects. | Queries requesting that version receive `RequestError.Unavailable` before issuing SQL for those objects. |
| Replaying | The schema preparation receipt is committed. The generation starts at `EventCursor.Start` and advances only with its own rows. | Queries for that version remain unavailable. Any old version still served uses its own schema and checkpoint. |
| Active | The candidate proved it consumed the required source range. A conditional update selects it for the logical projection. | Queries for that version can open a read against the selected generation and report any remaining lag. |

Preparation must be idempotent. If a worker fails after creating some objects or loses the receipt
reply, a later owner runs the same preparation for the same generation and observes the durable
state before replay. The application chooses names and schema definitions up front. The first
implementation can use generation-specific tables in one Cassie database so schema creation can
be retried independently of the receipt. An unexpected binding or unsupported state fails with a
projection-specific diagnostic.

Record a finite replay target from the exact bound pattern when the candidate starts. A busy
source can keep appending faster than a replay closes the final gap, so activation must not depend
on observing a moment with no pending work. Prove the candidate consumed the target and committed
its rows and checkpoint. With opaque cursors, prove this through the provider or by observing
the target cursor in the ordered replay and recording its passage with the checkpoint. A
nonempty target needs a verifiable source record and the complete required history. A valid
tail cursor alone cannot show that earlier records are still retained. A source that cannot
establish the required history, including one whose earliest records have expired, leaves the
candidate unavailable. An empty source can activate at `EventCursor.Start` once the source
establishes that the relevant history is complete. After activation,
the worker continues from the candidate's committed checkpoint. The normal freshness contract
reports any remaining lag and applications can require fresher data for a given read.
[Freshness semantics](projectors-and-reactors.md#observe-freshness-for-an-advisory-read)

Record activation with a conditional write for the expected active and candidate generations,
their ownership revision and the replay evidence. If ownership changes or the activation reply is
lost, reload the generation record before taking another action. Reading the active generation
and its rows must use a consistent selection. During a rolling deployment a host requesting a
version that is no longer active receives an unavailable result until it is upgraded. Returning
unavailable before issuing an incompatible query is part of the store binding. Retain the
preceding generation in the first implementation so an in-flight reader cannot lose its tables.
Retirement requires an explicit policy and proof that readers and writers have drained.

## Proposal for retiring a generation

The deployment owner chooses when a binding can be retired. An application supplies the exact
physical tables it owns exclusively and identifies the component, version, and binding from the
schema receipt. A checkpoint identity change alone supplies no evidence about who still uses
those tables. For a binding shared across tenants, retirement needs drain evidence for every
tenant using the binding.

The existing activation fence prevents a superseded writer from committing. An old reader
that opened before activation can still issue SQL after activation. A later read for that old
version returns retryable unavailable. The real-provider activation test keeps one old read
open across the version change and verifies both outcomes.

Use these requirements to decide the retirement policy:

- For retirement after activation, retain the old binding while any admitted readers can still
  use it. Start retirement only after the replacement has proved replay and the deployment
  owner has fenced old writes, closed read admission, and proved drain across replicas.
- A deployment that needs to drop before replay must explicitly quiesce the affected read and
  write paths. The owner proves drain and exclusive ownership before deleting the binding. Serve
  retryable unavailability for the rebuilding projection until activation succeeds.
- Record the retired binding and ownership revision durably before issuing DDL, so a recovering
  owner targets the same objects. Reconcile uncertain DDL by checking whether those objects
  still exist. Record completion after confirming their removal, and keep the binding retired
  when a worker restarts or a deployment returns to an earlier shape under a new version.
  Reject stale ownership and keep retirement scoped to the declared binding and its progress.
- Exercise a lost response, a stale worker, an admitted reader, and an unrelated model with
  the same test database. The unrelated model keeps its rows and checkpoint through the
  retirement and replay.

[Portia retirement issue](https://github.com/cntryl/portia/issues/435) ·
[Coco deployment requirement](https://github.com/Comfort-Connect/coco-platform-core/issues/1145)

## Prove the first delivery

1. Use real Cassie and the Fitz event reader. Populate one projection at version 1 and another
   unrelated projection. Register version 2 with an added column and replay its history from the
   beginning. Verify the new shape and rows, independent tenant/pattern binding, unchanged
   unrelated progress, and stable checkpoints on a second startup at version 2.
2. Pause schema preparation and replay separately. Observe a retryable response from a version 2
   reader while a compatible version 1 reader continues to query its own committed data. Verify
   that the version 2 ready path exposes no partial result.
3. Race two replicas and release a stale owner after its replacement wins. Prove a stale owner
   cannot advance the candidate or replace the activation decision, and a writer bound to the old
   version cannot touch the new generation. Resume after interruption during preparation, replay,
   and activation.
4. Exercise ambiguous Cassie commit outcomes and a bad source cursor. Verify the framework reloads
   authoritative state before retrying and the caller continues to receive an explicit unavailable
   state until the new generation is ready. Leave schema retirement and additional backends for
   their own qualification.
