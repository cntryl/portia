---
name: portia-projector-design
description: Design or review a Portia projector and its read model. Use to choose Fitz, Cassie, or a custom adapter and to design writes, checkpoints, replay, and rebuilds.
license: Apache-2.0
---

# Design Portia projectors

Identify the query the model serves, the committed facts it derives from, and how much staleness the
caller can tolerate. Treat the read model as advisory when a command needs a business decision.

## Choose the repository by its reads and commit boundary

| Requirement | Adapter choice |
| --- | --- |
| Reads use known keys or bounded key lookups, and the app already uses Fitz. | Use an app repository derived from `FitzKvProjectionStore`. Define the keys the read port uses. Accounts reads one balance by tenant and account with `FitzAccountRepository`. |
| Reads need native SQL filters, ordering, pagination, joins, or aggregates. | Use an app repository derived from `CassieProjectionStore` when Cassie fits those queries. Accounts uses `CassieAccountRepository` for the balance directory with a minimum-balance filter, paging, and a total count. |
| The app needs another database or access pattern and the backend can atomically commit rows and checkpoint. | Use a custom adapter implementing `IProjectionStore`, or `RelationalProjectionStore` for supported ADO.NET transactions. Use a feature-owned write port and run `ProjectionStoreConformance` on the actual backend. |
| The target commits independently of the checkpoint, such as an HTTP search index. | Use a reactor. Give the delivery a stable identity and verify receiver-side deduplication or reconciliation. |

## Choose the atomic write path

1. Use a projector when the adapter can commit model changes and checkpoint progress in one
   transaction. Use a reactor with a stable effect identity when a target commits independently.
2. Keep the projector and its read and write ports in Core. In shared host setup, choose the
   repository and create one `CheckpointIdentity` for the projector, read side, and adapter. A
   feature registration helper can accept that identity and call
   `AddProjector<TProjector, TWritePort>(identity)`.
3. Bind the injected write port once as an unkeyed scoped adapter implementing `IProjectionStore`.
   Portia uses that same instance for model mutation and checkpoint progress. Join the active batch
   transaction in each write method. Give queries a separate read-only port.
4. Apply committed facts in source order. Scope the model and progress by the tenant, source, and
   generation. When a query needs to verify the source of a value, commit its `DomainEventPosition`
   alongside the model and checkpoint.

## Choose a rebuild path

| Requirement | Rebuild and read behavior |
| --- | --- |
| Change the shape of a supported versioned Cassie model and allow downtime. | Keep the projector name, bound source, database, and exclusively owned tables stable. Increase the adapter's schema version and create the identity with `CheckpointIdentity.ForVersion`. Portia fences the old writer, recreates the owned tables, and replays retained events. Versioned reads return retryable unavailability until replay reaches the captured target. |
| Change provider or keep serving during a rebuild. | Run a separate candidate from the retained source with isolated data and progress. Keep the current model serving. Verify the candidate's checkpoint against the cutover target and check representative authorized queries, then route reads through application composition. |

Keep row and checkpoint commits atomic in both paths. Use explicit candidate progress for manual
rebuilds on stores without automatic version activation.
[Versioned Cassie rebuild](https://github.com/cntryl/portia/blob/main/docs/projection-rebuild-design.md) ·
[Provider and candidate guidance](https://github.com/cntryl/portia/blob/main/docs/projectors-and-reactors.md#storage-implementations)

## Recover from the durable checkpoint

| What happened | What the runner or adapter should do |
| --- | --- |
| The handler failed or the transaction was rolled back. | Discard the batch. Resume from the previous committed checkpoint. |
| The commit was confirmed. | Rows and checkpoint advanced together. Resume after the committed batch. |
| The response was lost and the commit is unknown. | Reload the stored checkpoint before replaying. If the batch committed, resume after it. If the prior checkpoint is still current, replay from there. Wait for authoritative progress when it cannot be read. |

## Good example — project the account balance

`AccountProjector` handles an opening with a zero balance and adds each committed
`TransactionPosted.AmountCents` to the affected balance. The projector writes through
`IAccountProjectionRepository`. The scoped store commits the changed balances and the next
checkpoint together. After a failed batch, the worker resumes from stored progress and each
posting contributes to the balance once.

The versioned Cassie host creates the identity with `CheckpointIdentity.ForVersion` using the
projector name, the fixed source pattern, and `CassieAccountRepository.SchemaVersion`. It passes
the same identity to the feature's `AddAccountProjection` helper and the Cassie repository
registration. The host binds `IAccountProjectionRepository` once as an unkeyed scoped alias for
`CassieAccountRepository`. The read side uses the same identity and versioned readiness checks.
[Accounts host composition](https://github.com/cntryl/portia/blob/main/example/src/Acme.Accounts.Host/Persistence/AccountsStorage.cs#L59-L75) ·
[Provider-neutral projector registration](https://github.com/cntryl/portia/blob/main/example/src/Acme.Accounts.Core/Features/Accounts/AccountsPortiaExtensions.cs#L42-L48)

## Bad example — update and notify independently

A `TransactionPosted` handler writes the new balance through an autocommit connection, calls a
billing API, and reports success. If the checkpoint commit fails, replay can add the amount twice
and call billing again. Stage the balance through the scoped projection adapter and move the billing
effect to a replay-safe reactor.

Fetching every Fitz balance and sorting it in the handler to serve a filtered directory page scales
with the whole directory. Use a queryable Cassie model for that directory, or maintain a bounded KV
access path when the query and its ordering are fixed.

## Evidence to produce

- Use `ProjectorScenario` or the registered application fixture to assert the derived rows for
  the affected facts. For ordered updates, include an interleaved fact that separates event groups.
  [Accounts posting batch test](https://github.com/cntryl/portia/blob/main/example/test/Acme.Accounts.Core.Tests/AccountProjectionBatchTests.cs)
- Force a checkpoint commit failure and assert the model and checkpoint roll back together. Resume
  from committed progress and assert each posting contributes once. Lose a reply after a successful
  commit and verify the same batch is not applied again. Run `ProjectionStoreConformance` against
  a custom adapter's real backend.
  [PostgreSQL rollback and lost-commit tests](https://github.com/cntryl/portia/blob/main/example/test/Acme.Accounts.Integration.Tests/PostgresProjectionTests.cs)
- For a versioned rebuild, prove the old writer is fenced and reads resume at the recorded target.
  For a separate candidate, prove the serving model stays readable during replay and check the
  candidate before switching reads.
