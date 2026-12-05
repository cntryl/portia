namespace Cntryl.Portia;

/// <summary>A captured read model and the measured freshness of its projection snapshot.</summary>
/// <param name="Model">The model from the captured snapshot. Null can represent an absent row.</param>
/// <param name="Freshness">Source progress relative to the checkpoint committed with the model.</param>
public sealed record ProjectionObservation<TModel>(TModel Model, ProjectionFreshness Freshness);
