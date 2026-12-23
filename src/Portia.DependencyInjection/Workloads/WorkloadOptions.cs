namespace Cntryl.Portia;

/// <summary>Configures one explicit component registration.</summary>
public sealed class WorkloadOptions
{
    /// <summary>Stable names of additional shared dependencies such as a communications provider.</summary>
    public ICollection<string> Dependencies { get; } = new HashSet<string>(StringComparer.Ordinal);

    /// <summary>
    ///     Gets or sets the delay between completed passes when no event notification is available. With a
    ///     notification subscription, passes run when woken instead; see <see cref="BackstopInterval" />.
    /// </summary>
    public TimeSpan PollInterval { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>
    ///     Gets or sets how long a workload with a healthy notification subscription waits without a wakeup
    ///     before it re-reads durable state anyway; defaults to 10 minutes. Notifications are wakeups, and a
    ///     lost one is recovered by this sweep or by the gap signals of reconnects and overflow. Each wait is
    ///     jittered between half and all of the interval so a fleet's sweeps do not coincide.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is not positive.</exception>
    public TimeSpan BackstopInterval
    {
        get;
        set
        {
            ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(value, TimeSpan.Zero);
            field = value;
        }
    } = TimeSpan.FromMinutes(10);

    /// <summary>
    ///     Gets or sets projection/reaction batch limits and rebuild settings. A reactor starts from the options
    ///     set with <see cref="PortiaBuilder.UseReactorProcessing" />, if any.
    /// </summary>
    public ProjectionRunOptions Processing { get; set; } = ProjectionRunOptions.Default;

    /// <summary>Gets or sets the consecutive failed-pass limit; permanent handler results fault immediately.</summary>
    public int FailureAttemptLimit { get; set; } = 10;

    /// <summary>Gets or sets the maximum delay between failed-pass attempts.</summary>
    public TimeSpan MaximumFailureDelay { get; set; } = TimeSpan.FromMinutes(1);
}
