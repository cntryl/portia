using System.Collections.Generic;

namespace Acme.Accounts.Integration.Tests;

sealed class UnconfirmedAccountProjection<TStore>(TStore inner, ProjectionResponseLoss drop)
    : IProjectionSourceStore, IAccountProjectionRepository, IVersionedProjectionStore
    where TStore : IProjectionSourceStore, IAccountProjectionRepository, IVersionedProjectionStore
{
    public ValueTask<(AccountReadModel? Balance, AccountProjectionHistory? History)> GetForUpdateAsync(ProjectionWriteBatch batch, Uuid accountId, CancellationToken ct) =>
        inner.GetForUpdateAsync(batch, accountId, ct);

    public ValueTask<DomainEventPosition?> ReadCheckpointSourceAsync(ProjectionBatchContext context, CancellationToken ct) =>
        inner.ReadCheckpointSourceAsync(context, ct);

    public ValueTask StageCheckpointSourceAsync(ProjectionWriteBatch batch, DomainEventPosition source, CancellationToken ct) =>
        inner.StageCheckpointSourceAsync(batch, source, ct);

    public ValueTask SaveAsync(ProjectionWriteBatch batch, AccountReadModel account, AccountProjectionHistory history, CancellationToken ct) =>
        inner.SaveAsync(batch, account, history, ct);

    public ValueTask<Dictionary<Uuid, AccountProjectionEntry>> LoadBatchAsync(ProjectionWriteBatch batch, IReadOnlySet<Uuid> accountIds, CancellationToken ct) =>
        inner.LoadBatchAsync(batch, accountIds, ct);

    public ValueTask SaveBatchAsync(ProjectionWriteBatch batch, IReadOnlyCollection<AccountProjectionEntry> updates, CancellationToken ct) =>
        inner.SaveBatchAsync(batch, updates, ct);

    public ValueTask<ProjectionCheckpoint> LoadCheckpointAsync(CheckpointIdentity identity, CancellationToken ct = default) =>
        inner.LoadCheckpointAsync(identity, ct);

    public async ValueTask<IProjectionBatch> BeginAsync(ProjectionBatchContext context, CancellationToken ct = default) =>
        new UnconfirmedBatch(await inner.BeginAsync(context, ct), drop);

    ProjectionRebuildStrategy IVersionedProjectionStore.RebuildStrategy => inner.RebuildStrategy;

    long? IVersionedProjectionStore.ModelVersion => inner.ModelVersion;

    void IVersionedProjectionStore.ValidateVersion(long? version) => inner.ValidateVersion(version);

    ValueTask IVersionedProjectionStore.PrepareVersionAsync(
        CheckpointIdentity identity,
        long version,
        ProjectionVersionOwner owner,
        IDomainEventReader source,
        CancellationToken ct
    ) => inner.PrepareVersionAsync(identity, version, owner, source, ct);

    ValueTask IVersionedProjectionStore.ActivateVersionAsync(
        ProjectionCheckpoint checkpoint,
        bool sourceDrained,
        CancellationToken ct
    ) => inner.ActivateVersionAsync(checkpoint, sourceDrained, ct);

    sealed class UnconfirmedBatch(IProjectionBatch inner, ProjectionResponseLoss drop) : IProjectionBatch, IProjectionCommitEvidence
    {
        public ProjectionWriteBatch? Writes => inner.Writes;

        public ProjectionCommitOutcome CommitOutcome { get; private set; }

        public async ValueTask CommitAsync(ProjectionCheckpoint checkpoint, CancellationToken ct = default)
        {
            await inner.CommitAsync(checkpoint, ct);
            CommitOutcome = ProjectionCommitOutcome.Committed;

            if (drop.Armed)
            {
                drop.Armed = false;
                CommitOutcome = ProjectionCommitOutcome.Unconfirmed;
                throw new InvalidOperationException("The acknowledgement was lost.");
            }
        }

        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }
}
