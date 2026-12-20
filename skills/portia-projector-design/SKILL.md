---
name: portia-projector-design
description: Design or review a Portia projector and its read model. Use to choose Fitz, Cassie, or a custom adapter and to design bounded writes, checkpoints, replay, and rebuilds.
license: Apache-2.0
---

# Design Portia projectors

Identify the query the model serves, the committed facts it derives from, and how much staleness the
caller can tolerate. Treat the read model as advisory when a command needs a business decision.

Use the [query-design skill](../portia-query-design/SKILL.md) to define freshness and absence,
the [event-design skill](../portia-event-design/SKILL.md) for fact shape and ordering, and the
[test-authoring skill](../portia-test-authoring/SKILL.md) for atomic rollback and replay evidence.
Use a reactor instead when the target has its own commit boundary.

## Completion criteria

The projector design is complete when the served query, source ordering, model scope, adapter,
bounded batch work, checkpoint transaction, recovery path, and rebuild strategy are explicit.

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

## Bound the work inside a batch

Identify which keys one fact can add, update, or remove. Write only the changes the model needs.
When the stored row and its required source evidence are unchanged, skip that row's write and
advance the checkpoint through the same batch. Preserve evidence that a particular fact was applied
where a caller relies on it, even if the visible value stays the same.

`MaxBatchSize` caps source events. Check the adapter's limits on affected rows, bytes, and staged
mutations separately. Test representative batches and the largest supported single-event fan-out
on the real backend. When a single event exceeds the supported write budget, revisit the shape of
the model or how work is bounded while preserving the row and checkpoint transaction.

## Choose a rebuild path

| Requirement | Rebuild and read behavior |
| --- | --- |
| Change the shape of a supported versioned Cassie model and allow downtime. | Keep the projector name, bound source, database, and exclusively owned tables stable. Increase the adapter's schema version and create the identity with `CheckpointIdentity.ForVersion`. Portia fences the old writer, recreates the owned tables, and replays retained events. Versioned reads return retryable unavailability until replay reaches the captured target. |
| Change provider or keep serving during a rebuild. | Run a separate candidate from the retained source with isolated data and progress. Keep the current model serving. Verify the candidate's checkpoint against the cutover target and check representative authorized queries, then route reads through application composition. |

Keep row and checkpoint commits atomic in both paths. Use explicit candidate progress for manual
rebuilds on stores without automatic version activation.

## Recover from the durable checkpoint

| What happened | What the runner or adapter should do |
| --- | --- |
| The handler failed or the transaction was rolled back. | Discard the batch. Resume from the previous committed checkpoint. |
| The commit was confirmed. | Rows and checkpoint advanced together. Resume after the committed batch. |
| The response was lost and the commit is unknown. | Reload the stored checkpoint before replaying. If the batch committed, resume after it. If the prior checkpoint is still current, replay from there. Wait for authoritative progress when it cannot be read. |

## Good example — project the account balance

```csharp
public sealed class AccountProjector(IAccountProjectionRepository repository)
    : IProjectorHandler<AccountOpened>, IProjectorHandler<TransactionPosted>
{
    public async ValueTask<Result> HandleAsync(IProjectorContext<AccountOpened> context, CancellationToken ct)
    {
        var opening = DomainEventPosition.FromRecord(context.Source);
        await repository.InitializeAsync(context.Batch, context.Trigger.Metadata.AggregateId, opening, ct);
        return Result.Success;
    }

    public async ValueTask<Result> HandleAsync(IProjectorContext<TransactionPosted> context, CancellationToken ct)
    {
        var position = DomainEventPosition.FromRecord(context.Source);
        await repository.ApplyPostingAsync(context.Batch, context.Trigger.AccountId, context.Trigger.AmountCents, position, ct);
        return Result.Success;
    }
}
```

The scoped repository uses the handler's write batch so changed balances and the next
checkpoint commit together. After a failed batch, the worker resumes from stored progress and each
posting contributes once. In shared host setup, create one `CheckpointIdentity` (using
`CheckpointIdentity.ForVersion` for a versioned Cassie schema), pass it to the feature's
registration helper and the adapter, and bind `IAccountProjectionRepository` once as an unkeyed
scoped alias for the concrete store.

## Bad example — update and notify independently

A `TransactionPosted` handler writes the new balance through an autocommit connection, calls a
billing API, and reports success. If the checkpoint commit fails, replay can add the amount twice
and call billing again. Stage the balance through the scoped projection adapter and move the billing
effect to a replay-safe reactor.

Fetching every Fitz balance and sorting it in the handler to serve a filtered directory page scales
with the whole directory. Use a queryable Cassie model for that directory, or maintain a bounded KV
access path when the query and its ordering are fixed.

Rewriting a full directory on each profile edit can hit the write budget even at batch size one.
Update the affected entries and verify the largest expected edit against the actual provider.

## Evidence to produce

- Use `ProjectorScenario` or the registered application fixture to assert the derived rows for
  the affected facts. For ordered updates, include an interleaved fact that separates event groups.
- Force a checkpoint commit failure and assert the model and checkpoint roll back together. Resume
  from committed progress and assert each posting contributes once. Lose a reply after a successful
  commit and verify the same batch is not applied again. Run `ProjectionStoreConformance` against
  a custom adapter's real backend.
- For a versioned rebuild, prove the old writer is fenced and reads resume at the recorded target.
  For a separate candidate, prove the serving model stays readable during replay and check the
  candidate before switching reads.
- When optimizing a write path, assert which rows change, which stay the same, and what proves
  progress. Measure the actual staged work and verify rollback and replay at a representative
  workload boundary.
