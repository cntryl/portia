namespace Cntryl.Portia;

/// <summary>Identifies a version of the schema and logic for one Cassie read model.</summary>
public sealed class CassieProjectionVersion
{
    /// <summary>Declares a stable projector name and a positive generation.</summary>
    /// <param name="componentName">The projector's stable workload name.</param>
    /// <param name="version">The increasing projection version.</param>
    public CassieProjectionVersion(string componentName, long version)
    {
        _ = IdentityText.Require(componentName, nameof(componentName));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(version);
        ComponentName = componentName;
        Version = version;
    }

    /// <summary>Gets the stable projector name.</summary>
    public string ComponentName { get; }

    /// <summary>Gets the configured projection version.</summary>
    public long Version { get; }
}

/// <summary>Shares a repository's version declaration with its hosted workload.</summary>
public interface ICassieVersionedProjectionRepository
{
    /// <summary>Gets the version used by this repository's constructor and registration.</summary>
    static abstract CassieProjectionVersion ProjectionVersion { get; }
}
