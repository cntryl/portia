namespace Cntryl.Portia;

/// <summary>Bounds startup dependency validation and provider initialization.</summary>
public sealed class PortiaStartupOptions
{
    /// <summary>The time allowed for dependencies and provider initialization after the host starts its listeners.</summary>
    public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(60);

    /// <summary>The time allowed for a single dependency check, during startup or readiness reporting.</summary>
    public TimeSpan CheckTimeout { get; set; } = TimeSpan.FromSeconds(5);

    internal void Validate()
    {
        ValidateTimeout(Timeout, nameof(Timeout));
        ValidateTimeout(CheckTimeout, nameof(CheckTimeout));

        static void ValidateTimeout(TimeSpan timeout, string name)
        {
            if (timeout <= TimeSpan.Zero || timeout.TotalMilliseconds > uint.MaxValue - 1)
                throw new ArgumentOutOfRangeException(name);
        }
    }
}
