# Projection versions and rebuilds

The projector declares which model shape it can write. A stable projection identity combines
the component name and its bound event pattern, including tenant ownership where applicable.
Each build has its own generation and a declared model version. Build progress, model data, and
source evidence belong to that generation. A failed or discarded build can be retried with a
fresh generation of the same model version.

Portia owns preparation, replay, readiness, and fenced activation. The application owns the schema
and the decision to accept its results. It can choose to activate a build automatically when ready
or provide an explicit approval step after checking candidate queries. Providers implement the
durable transitions and publish which generation is currently serving.

## One lifecycle

1. **Prepare.** Claim the exact generation and its schema objects. Record the event source, the
   current serving generation, and a retained replay target from that source. Capture an explicit
   empty-source target when applicable. Concurrent or stale owners cannot replace the candidate
   schema after a successor takes over.
2. **Replay.** Apply committed events to the candidate. Commit model data and progress in one
   write. Confirm any provider-specific source evidence at resume. Candidate failure leaves a
   side-by-side serving generation available. Missing required history keeps the candidate unready.
3. **Ready.** Require a committed checkpoint at or beyond the captured target and matching source
   provenance. The target is a reproducible replay bound. A ready model can still lag events
   appended after the capture. Candidate queries address a specific generation for business
   checks. Ordinary queries follow the serving generation.
4. **Activate.** Publish the active generation with a fenced compare-and-advance from the
   recorded predecessor. The readiness receipt must identify the exact source, build, target,
   and version being activated. A changed predecessor, superseded build, or stale owner rejects
   activation. A lost acknowledgment is resolved by re-reading the durable publication.
5. **Serve.** Pin the selected generation and a compatible read adapter for the whole query.
   Revalidate before returning if an overlapping activation can replace that generation or
   change its schema underneath the query. A reader that cannot serve the selected shape returns
   retryable unavailability. A provider can return an already-pinned result when that generation
   stays intact for the query. Freshness-sensitive callers still use the ordinary freshness check.

Side-by-side rebuild is the default when a provider can isolate generations, publish activation
atomically, and keep pinned reads safe. In-place rebuild is an explicit strategy for a provider
with exclusive schema ownership. It withdraws read readiness before DDL and restores readiness
after replay. A restart resumes from durable preparation and progress. For rollback, build and
activate the earlier shape as a fresh generation under the same readiness rules. An old copy can
remain available to inspect until cleanup, and its former readiness does not authorize reactivation
after later writes or source changes.

## Accounts migration

| Provider | Today | Target |
| --- | --- | --- |
| Cassie | The adapter declares `SchemaVersion`. Portia takes the owned tables offline, prepares and replays behind a version fence, then reopens reads. | Adopt the shared lifecycle with explicitly selected in-place rebuild. Keep the atomic DDL receipt and the fence against old workers and readers. Side-by-side availability needs its own provider qualification. |
| Fitz KV | A separate fleet replays into a manually named generation. Accounts checks the candidate then deploys reader configuration pointing to it. | Keep each generation in an isolated KV resource. Add durable readiness and a fenced active-generation record. Readers pin the resolved compatible generation without a configuration rollout. |
| PostgreSQL | Separate model keys and checkpoint rows hold a candidate. Accounts switches reader configuration after comparing results. | Keep isolated generation keys. Publish readiness and activation with the database's transactional fencing, and pin reads to the selected generation. |

The migration replaces Cassie's provider-specific version declaration and the other adapters'
manual Accounts configuration switch with shared projector version declaration and activation.
This is a breaking composition change for **000.026**. Provider implementation issues must
settle the source binding and active pointer format before old readers or generations are retired.
Each provider qualifies competing activations, source replacement, stale commits, lost
acknowledgments, mixed reader versions, and queries crossing cutover. Keep publication
disabled during rollout until every eligible reader follows the active-generation contract
or deployment routing has removed legacy readers. Test an old reader during that interval and
again after publication. A reader that still follows static configuration can keep returning
old data after a pointer switch. Cassie's shared startup DDL ownership can land first while
preserving its current version receipt.

## Application-owned relational providers

A relational repository implements `IVersionedProjectionStore` to participate in the same
runner lifecycle. Its versioned batches must obtain native write authority before touching
model rows. Keep that authority through the transaction that commits both the data and
checkpoint. In-progress claims retain the same `ProjectionVersionOwner` and attempted fence
after an uncertain outcome. Treat source cursors as opaque and compare them through
`IProjectionRebuildSource`.

The Accounts PostgreSQL adapter locks one publication row per bound pattern when acquiring a
generation fence, writing a versioned batch, or publishing. It commits the active pointer after
checking the exact generation, predecessor, target, and durable checkpoint. Reopening the native
metadata confirms a publication whose acknowledgement was lost. Ordinary versioned reads resolve
the pointer and query model rows in one repeatable-read transaction. Explicit generation
inspection remains available for comparing individual builds.

## Source evidence for projections and reads

Portia can stage and verify checkpoint evidence generically. A store implementing
`IProjectionSourceStore` commits a source stream, offset, and event ID with its model and
checkpoint. Portia matches that position against the configured reader on resume. This
guards against a valid-looking checkpoint from an independently restored or replaced source
when the last committed record is missing or different. Checkpoint CAS fences writers and
progress. A selected generation is checked through its identity. Two source copies with the same
anchor still need an independent binding or incarnation check when source replacement matters.

A query for one account can check evidence at that account's opening and last applied posting.
That catches missing entries for accounts known to the source, stale rows from a mismatched
restore, and evidence accidentally associated with a different account. An aligned restore can
still be stale, and a matching checkpoint for the whole projection cannot prove the validity of
an individual row. A generation mix-up that points at the same events can also pass position
checks. Query routing, freshness, and record provenance each establish different facts.

Keep per-entry evidence opt-in. Use `DomainEventPosition.MatchesAsync` for an individual stored
source position and add resource-specific checks when interpreting that event. The application
decides which entries need evidence, how to handle missing rows, and when the cost of extra source
reads is warranted. For Accounts, the event must be a posting for the requested account and
tenant. A generic comparison of event IDs cannot establish that relationship or prove the balance.
Keep framework-owned checkpoint evidence on stores that implement it. The existing helper is
enough for this decision. Advisory reads still require the authoritative business outcomes
described in [validation authority](validation-authority.md).
