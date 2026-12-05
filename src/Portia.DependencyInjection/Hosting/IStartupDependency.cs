namespace Cntryl.Portia;

/// <summary>Checks whether a required dependency can accept work.</summary>
public interface IStartupDependency
{
    /// <summary>Performs one cancellable attempt. Portia owns retry timing and creates a fresh scope for each attempt.</summary>
    /// <param name="ct">Cancels the attempt.</param>
    /// <returns>The observed state of the dependency.</returns>
    ValueTask<StartupDependencyStatus> CheckAsync(CancellationToken ct);
}

/// <summary>The outcome of one dependency check.</summary>
public enum StartupDependencyStatus
{
    /// <summary>The dependency may recover within the startup budget.</summary>
    TemporarilyUnavailable,

    /// <summary>The dependency can accept work.</summary>
    Ready,

    /// <summary>Startup must fail without retrying this dependency.</summary>
    PermanentlyFailed
}
