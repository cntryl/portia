namespace Cntryl.Portia;

/// <summary>An immutable application workload declaration, independent of infrastructure.</summary>
public sealed record WorkloadRegistration
{
    internal WorkloadRegistration(
        IWorkloadDescriptor descriptor,
        string name,
        WorkloadScope scope,
        Action<WorkloadOptions>? configure,
        long? projectionVersion = null
    )
    {
        if (!Enum.IsDefined(scope))
            throw new ArgumentOutOfRangeException(nameof(scope), scope, "Choose a defined workload scope.");

        var options = new WorkloadOptions();
        configure?.Invoke(options);
        ArgumentNullException.ThrowIfNull(options.Processing);
        options.Processing = ApplyProjectionVersion(name, options.Processing, projectionVersion);
        Scope = scope;
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(options.PollInterval, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfLessThan(options.FailureAttemptLimit, 1);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(options.MaximumFailureDelay, TimeSpan.Zero);
        options.Processing.Validate();
        _ = IdentityText.Require(name, nameof(name));
        Name = name;

        if (!descriptor.SupportsRebuild &&
            // Asked of the descriptor rather than tested against a known descriptor type, so a
            // component kind added later answers for itself instead of silently gaining rebuilds.
            options.Processing.GenerationId is not null)
        {
            throw new ArgumentException("Reactors do not support projection rebuild generations.", nameof(configure));
        }


        Descriptor = descriptor;
        ComponentType = descriptor.ComponentType;
        PollInterval = options.PollInterval;
        BackstopInterval = options.BackstopInterval;
        FailureAttemptLimit = options.FailureAttemptLimit;
        MaximumFailureDelay = options.MaximumFailureDelay;
        Processing = options.Processing;
    }

    /// <summary>Gets the explicitly selected component type.</summary>
    public Type ComponentType { get; }

    internal IWorkloadDescriptor Descriptor { get; }

    /// <summary>Gets the execution scope.</summary>
    public WorkloadScope Scope { get; }

    /// <summary>
    ///     Gets the stable hosted identity used for ownership, checkpoints, and reactor effects.
    ///     Constructor-selected component names apply only when a component is driven manually.
    /// </summary>
    public string Name { get; }

    /// <summary>Gets the delay between passes.</summary>
    public TimeSpan PollInterval { get; }

    /// <summary>Gets how long a subscribed workload waits without a wakeup before re-reading durable state.</summary>
    public TimeSpan BackstopInterval { get; }

    /// <summary>Gets the consecutive failed-pass limit before the hosted worker faults.</summary>
    public int FailureAttemptLimit { get; }

    /// <summary>Gets the maximum delay between failed-pass attempts.</summary>
    public TimeSpan MaximumFailureDelay { get; }

    /// <summary>Gets batch processing settings.</summary>
    public ProjectionRunOptions Processing { get; private set; }

    internal void ApplyProjectionVersion(long? version)
    {
        Processing = ApplyProjectionVersion(Name, Processing, version);
        Processing.Validate();
    }

    static ProjectionRunOptions ApplyProjectionVersion(
        string name,
        ProjectionRunOptions processing,
        long? version
    )
    {
        if (version is not long declared)
            return processing;

        if (processing.Version is { } configured && configured != declared)
        {
            throw new InvalidOperationException(
                $"Projector '{name}' uses version {declared}, not configured version {configured}.");
        }

        var versionId = CheckpointIdentity.VersionId(declared);

        if (processing.RebuildId is { } rebuildId && rebuildId != versionId)
        {
            throw new InvalidOperationException(
                $"Projector '{name}' combines store version {declared} with rebuild '{rebuildId}'.");
        }

        return processing with { Version = declared, RebuildId = null };
    }

    internal TimeSpan GetFailureDelay(int consecutiveFailures) =>
        WorkloadFailureBackoff.Delay(PollInterval, MaximumFailureDelay, consecutiveFailures);
}
