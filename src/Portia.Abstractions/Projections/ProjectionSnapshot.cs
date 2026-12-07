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
    DomainEventPosition? Source)
{
    /// <summary>Transforms the captured model while retaining its snapshot evidence.</summary>
    /// <typeparam name="TOut">The model type returned by the transformation.</typeparam>
    /// <param name="map">Transforms the captured model.</param>
    /// <returns>The transformed model and its original evidence.</returns>
    public ProjectionSnapshot<TOut> Map<TOut>(Func<TModel, TOut> map)
    {
        ArgumentNullException.ThrowIfNull(map);
        return new ProjectionSnapshot<TOut>(map(Model), Identity, Checkpoint, Source);
    }
}
