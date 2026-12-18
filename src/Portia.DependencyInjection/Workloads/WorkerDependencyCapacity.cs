namespace Cntryl.Portia;

/// <summary>Declares a per-worker concurrency limit and optional pressure signal for an application dependency.</summary>
public sealed class WorkerDependencyCapacity
{
    /// <summary>Creates one dependency capacity declaration.</summary>
    /// <param name="dependency">The exact name used in <see cref="WorkloadOptions.Dependencies"/>.</param>
    /// <param name="maximumConcurrency">The maximum concurrent passes using the dependency, or null for no fixed limit.</param>
    /// <param name="isCapacityFailure">Recognizes a dependency-capacity refusal that should reduce admission.</param>
    /// <param name="duringHandling">Whether the pressure signal applies to handler failures.</param>
    /// <exception cref="ArgumentException">The dependency is blank or neither capacity setting is supplied.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The concurrency limit is not positive.</exception>
    public WorkerDependencyCapacity(
        string dependency,
        int? maximumConcurrency = null,
        Func<Exception, bool>? isCapacityFailure = null,
        bool duringHandling = false
    )
    {
        Dependency = IdentityText.Require(dependency, nameof(dependency));

        if (maximumConcurrency is { } maximum)
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(maximum, 1);
        }
        else if (isCapacityFailure is null)
        {
            throw new ArgumentException("A concurrency limit or capacity failure classifier is required.",
                nameof(maximumConcurrency));
        }

        MaximumConcurrency = maximumConcurrency;
        IsCapacityFailure = isCapacityFailure;
        DuringHandling = duringHandling;
    }

    /// <summary>Gets the exact dependency name.</summary>
    public string Dependency { get; }

    /// <summary>Gets the maximum concurrent passes, or null when only a pressure signal is configured.</summary>
    public int? MaximumConcurrency { get; }

    /// <summary>Gets the predicate that recognizes a capacity refusal.</summary>
    public Func<Exception, bool>? IsCapacityFailure { get; }

    /// <summary>Gets whether the predicate applies to failures thrown during handler execution.</summary>
    public bool DuringHandling { get; }
}
