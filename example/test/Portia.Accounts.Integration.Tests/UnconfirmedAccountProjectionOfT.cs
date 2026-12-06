using System.Collections.Generic;

namespace Portia.Accounts.Integration.Tests;

sealed class UnconfirmedAccountProjection<TStore>(TStore inner, ProjectionResponseLoss drop)
    : IProjectionSourceStore, IAccountProjectionRepository where TStore : IProjectionSourceStore, IAccountProjectionRepository
{
    public ValueTask<(AccountReadModel? Balance, AccountProjectionHistory? History)> GetForUpdateAsync(Uuid accountId, CancellationToken ct) =>
        inner.GetForUpdateAsync(accountId, ct);

    public ValueTask<DomainEventPosition?> ReadCheckpointSourceAsync(ProjectionBatchContext context, CancellationToken ct) =>
        inner.ReadCheckpointSourceAsync(context, ct);

    public ValueTask StageCheckpointSourceAsync(DomainEventPosition source, CancellationToken ct) =>
        inner.StageCheckpointSourceAsync(source, ct);

    public ValueTask SaveAsync(AccountReadModel account, AccountProjectionHistory history, CancellationToken ct) =>
        inner.SaveAsync(account, history, ct);

    public ValueTask<Dictionary<Uuid, AccountProjectionEntry>> LoadBatchAsync(IReadOnlySet<Uuid> accountIds, CancellationToken ct) =>
        inner.LoadBatchAsync(accountIds, ct);

    public ValueTask SaveBatchAsync(IReadOnlyCollection<AccountProjectionEntry> updates, CancellationToken ct) =>
        inner.SaveBatchAsync(updates, ct);

    public ValueTask<ProjectionCheckpoint> LoadCheckpointAsync(CheckpointIdentity identity, CancellationToken ct = default) =>
        inner.LoadCheckpointAsync(identity, ct);

    public async ValueTask<IProjectionBatch> BeginAsync(ProjectionBatchContext context, CancellationToken ct = default) =>
        new UnconfirmedBatch(await inner.BeginAsync(context, ct), drop);

    sealed class UnconfirmedBatch(IProjectionBatch inner, ProjectionResponseLoss drop) : IProjectionBatch, IProjectionCommitEvidence
    {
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
