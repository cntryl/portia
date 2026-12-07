namespace Cntryl.Portia;

/// <summary>Captures a read model and the progress evidence from one projection snapshot.</summary>
/// <typeparam name="TModel">The application read-model type.</typeparam>
/// <param name="Model">The model read from the captured snapshot.</param>
/// <param name="Identity">The projection identity used to capture the snapshot.</param>
/// <param name="Checkpoint">The projection checkpoint captured with the model.</param>
/// <param name="Source">The source record that advanced the captured checkpoint, if evidence was retained.</param>
public sealed record ProjectionSnapshot<TModel>(
    TModel Model,
    CheckpointIdentity Identity,
    ProjectionCheckpoint Checkpoint,
    DomainEventPosition? Source);
