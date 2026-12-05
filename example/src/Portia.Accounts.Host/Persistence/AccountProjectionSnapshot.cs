namespace Portia.Accounts.Host.Persistence;

/// <summary>The committed balance, checkpoint, and source evidence read from the same projection snapshot.</summary>
/// <param name="Checkpoint">The projection's committed progress.</param>
/// <param name="Balance">The balance for the requested account, when present.</param>
/// <param name="Source">The source record that advanced the projection to its checkpoint.</param>
/// <param name="History">Evidence for the requested balance.</param>
public sealed record AccountProjectionSnapshot(
    ProjectionCheckpoint Checkpoint,
    AccountReadModel? Balance,
    DomainEventPosition? Source,
    AccountProjectionHistory? History
);
