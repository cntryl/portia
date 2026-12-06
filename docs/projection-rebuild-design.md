# Versioned projection rebuilds

This proposal for [Portia #406](https://github.com/cntryl/portia/issues/406) starts with
Cassie. Changing an application read model's version should build the new shape from committed
events. During the rebuild, a query for the new shape should receive a retryable unavailable
result. The previous generation can continue to serve hosts that understand its schema.

Portia already runs work against an independent checkpoint when given a rebuild ID. Cassie
commits the rows and checkpoint together. The application can manually select a generation today.
The missing pieces are generation-aware schema preparation, durable activation, and query
routing for the requested version. [Projection storage contract](projectors-and-reactors.md#storage-implementations) ·
[Cassie projection contract](cassie-projections.md#supported-boundary)

## Registration and ownership

Register one stable projection name, its desired version, its source pattern and scope, and
an application-owned schema and repository binding for that version. The application opts in
to activation when replay reaches its recorded target. Keep the stable workload name across
deployments and derive the candidate's `CheckpointIdentity.RebuildId` from the version. A different version
selects a separate checkpoint and physical read-model objects for that projection. The provider
binding supplies the native schema and queries. One set of physical objects must belong to one
projection generation. Shared reference tables remain outside the lifecycle.

Use the existing workload ownership mechanism to schedule candidate work. Persist schema
preparation once per physical projection binding and version, and track replay and activation
separately for each bound source and tenant. Tenant workloads that share generation tables wait
on the same preparation receipt and keep independent checkpoints and row scopes. The rollout
replaces old workers so they surrender their workload ownership. Old readers can still use the
prior generation while its state lags.

A backend preflight must prove that a stale worker loses its authority at the commit boundary.
A current lease is useful for scheduling and cancellation, while Cassie has to enforce the
transaction's generation and ownership condition in the same commit as the changed rows and
checkpoint. A worker configured for a superseded version cannot reactivate that version.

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
