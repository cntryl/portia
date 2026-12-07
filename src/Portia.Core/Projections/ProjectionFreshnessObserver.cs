using System.Diagnostics.CodeAnalysis;

namespace Cntryl.Portia;

/// <summary>Measures the freshness of a repository's captured projection snapshot.</summary>
/// <param name="reader">The reader that issued the snapshot's checkpoint and can verify its committed source event.</param>
/// <param name="progressReader">An optional dedicated progress capability for the same source and cursors.</param>
public sealed class ProjectionFreshnessObserver(
    IDomainEventReader? reader = null,
    IDomainEventProgressReader? progressReader = null
)
{
    readonly IDomainEventProgressReader? _progressReader = progressReader ?? reader as IDomainEventProgressReader;

    /// <summary>Observes a captured snapshot or propagates its repository error.</summary>
    /// <typeparam name="TModel">The application read-model type.</typeparam>
    /// <param name="snapshot">The result of capturing the projection snapshot.</param>
    /// <param name="ct">Cancels the observation.</param>
    [SuppressMessage("ApiDesign", "RS0026", Justification = "Snapshot and repository-result inputs are distinct types.")]
    public async ValueTask<Result<ProjectionObservation<TModel>>> ObserveAsync<TModel>(
        Result<ProjectionSnapshot<TModel>> snapshot,
        CancellationToken ct = default
    )
    {
        ct.ThrowIfCancellationRequested();

        return snapshot.IsSuccess
            ? await ObserveAsync(snapshot.Value, ct).ConfigureAwait(false)
            : snapshot.Error;
    }

    /// <summary>Samples the source relative to one captured projection snapshot.</summary>
    /// <typeparam name="TModel">The application read-model type.</typeparam>
    /// <param name="snapshot">The model, identity, checkpoint, and source evidence captured together.</param>
    /// <param name="ct">Cancels the observation.</param>
    /// <remarks>Unavailable evidence yields unknown freshness. Cancellation propagates to the caller.</remarks>
    [SuppressMessage("ApiDesign", "RS0026", Justification = "Snapshot and repository-result inputs are distinct types.")]
    public async ValueTask<ProjectionObservation<TModel>> ObserveAsync<TModel>(
        ProjectionSnapshot<TModel> snapshot,
        CancellationToken ct = default
    )
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ct.ThrowIfCancellationRequested();
        var (model, identity, checkpoint, source) = snapshot;
        var pattern = identity.Pattern;
        var starting = checkpoint == ProjectionCheckpoint.Start;
        var freshness = new ProjectionFreshness(ProjectionFreshnessStatus.Unknown, null, null, null);

        if (pattern.IsTenantTemplate)
        {
            return new ProjectionObservation<TModel>(model,
                freshness with { Diagnostic = ProjectionFreshnessDiagnostic.TenantTemplateUnbound });
        }

        if (_progressReader is null)
        {
            return new ProjectionObservation<TModel>(model,
                freshness with { Diagnostic = ProjectionFreshnessDiagnostic.SourceUnavailable });
        }

        if (starting ? source is not null : reader is null || source is null || !Matches(pattern, source.Stream))
        {
            return new ProjectionObservation<TModel>(model,
                freshness with { Diagnostic = ProjectionFreshnessDiagnostic.SourceEvidenceMissing });
        }

        try
        {
            var sample = await _progressReader.GetProgressAsync(pattern, checkpoint.Cursor, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            freshness = freshness with { ObservedAt = sample.ObservedAt };

            if (sample.Position == checkpoint.Cursor &&
                (source is null || await source.MatchesAsync(reader!, ct).ConfigureAwait(false)))
            {
                freshness = Measure(sample, freshness);
            }
            else
            {
                freshness = freshness with { Diagnostic = ProjectionFreshnessDiagnostic.SourceEvidenceMissing };
            }

            ct.ThrowIfCancellationRequested();
        }
        catch (InvalidEventCursorException)
        {
            ct.ThrowIfCancellationRequested();
            freshness = freshness with { Diagnostic = ProjectionFreshnessDiagnostic.InvalidSourceCursor };
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            // A failed source probe is unavailable evidence for this successfully captured snapshot.
            ct.ThrowIfCancellationRequested();
            freshness = freshness with { Diagnostic = ProjectionFreshnessDiagnostic.SourceUnavailable };
        }

        return new ProjectionObservation<TModel>(model, freshness);
    }

    static bool Matches(EventStreamPattern pattern, EventStreamAddress stream) =>
        pattern.Realm == stream.Realm && (pattern.Area is null || pattern.Area == stream.Area) &&
        (pattern.Resource is null || pattern.Resource == stream.Resource);

    static ProjectionFreshness Measure(EventStreamProgress sample, ProjectionFreshness unknown)
    {
        var lowerBound = sample.PendingEvents ?? sample.PendingEventsLowerBound;

        if (sample.PendingEventsLowerBound > sample.PendingEvents || sample.IsCaughtUp == true && lowerBound > 0)
            return unknown;

        var status = sample.IsCaughtUp switch
        {
            true => ProjectionFreshnessStatus.CaughtUp,
            false => ProjectionFreshnessStatus.Behind,
            null when lowerBound > 0 => ProjectionFreshnessStatus.Behind,
            _ => ProjectionFreshnessStatus.Unknown
        };
        return new ProjectionFreshness(status, sample.PendingEvents, lowerBound, sample.ObservedAt);
    }
}
