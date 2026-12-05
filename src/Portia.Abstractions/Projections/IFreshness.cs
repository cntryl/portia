namespace Cntryl.Portia;

/// <summary>Reads a projection model together with point-in-time freshness evidence for advisory decisions.</summary>
public interface IFreshness<in TQuery, TModel>
{
    /// <summary>Returns the captured model and its freshness, or the error that prevented reading the snapshot.</summary>
    /// <remarks>Use a nullable model type to represent an absent row in a successfully captured snapshot.</remarks>
    ValueTask<Result<ProjectionObservation<TModel>>> ObserveAsync(TQuery query, CancellationToken ct = default);
}
