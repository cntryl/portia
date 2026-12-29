namespace Cntryl.Portia;

/// <summary>An immutable application workload declaration, independent of infrastructure.</summary>
public sealed record WorkloadRegistration
{
    internal WorkloadRegistration(
        IWorkloadDescriptor descriptor,
        string name,
        WorkloadScope scope,
        Action<WorkloadOptions>? configure,
        ProjectionRunOptions? defaultProcessing = null
    )
    {
        if (!Enum.IsDefined(scope))
            throw new ArgumentOutOfRangeException(nameof(scope), scope, "Choose a defined workload scope.");

        var options = new WorkloadOptions { Processing = defaultProcessing ?? ProjectionRunOptions.Default };
        configure?.Invoke(options);
        ArgumentNullException.ThrowIfNull(options.Processing);
        Scope = scope;
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(options.PollInterval, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(options.PollInterval, MaximumInterval);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(options.BackstopInterval, MaximumInterval);
        ArgumentOutOfRangeException.ThrowIfLessThan(options.FailureAttemptLimit, 1);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(options.MaximumFailureDelay, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(options.MaximumFailureDelay, MaximumInterval);
        options.Processing.Validate();
        _ = IdentityText.Require(name, nameof(name));
        Name = name;

        Dependencies = options.Dependencies.Select(name => IdentityText.Require(name, nameof(options.Dependencies)))
            .Append(WorkerAdmission.Events)
            .Append(descriptor.Kind == ProcessorKinds.Projector ? WorkerAdmission.Projections : WorkerAdmission.Operations)
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        Descriptor = descriptor;
        ComponentType = descriptor.ComponentType;
        PollInterval = options.PollInterval;
        BackstopInterval = options.BackstopInterval;
        FailureAttemptLimit = options.FailureAttemptLimit;
        MaximumFailureDelay = options.MaximumFailureDelay;
        Processing = options.Processing;
    }

    // The longest delay a timer can represent. A longer one would fail inside the shard that schedules it.
    static readonly TimeSpan MaximumInterval = TimeSpan.FromMilliseconds(uint.MaxValue - 1);

    /// <summary>Gets the explicitly selected component type.</summary>
    public Type ComponentType { get; }

    internal string[] Dependencies { get; }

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
    public ProjectionRunOptions Processing { get; }

    internal CheckpointIdentity? ProjectionIdentity => Descriptor.ProjectionIdentity;

    internal TimeSpan GetFailureDelay(int consecutiveFailures) =>
        WorkloadFailureBackoff.Delay(PollInterval, MaximumFailureDelay, consecutiveFailures);
}
