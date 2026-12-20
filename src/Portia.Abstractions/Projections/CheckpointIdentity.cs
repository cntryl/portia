using System.Globalization;

namespace Cntryl.Portia;

/// <summary>Identifies progress and projection data for one component, canonical stream pattern, and generation.</summary>
public sealed record CheckpointIdentity
{
    const string VersionPrefix = "version:";

    /// <summary>Creates a scoped checkpoint identity. Null rebuild IDs select live processing.</summary>
    /// <param name="componentName">The stable name of the projector or reactor that owns the progress.</param>
    /// <param name="pattern">The event streams the component consumes.</param>
    /// <param name="rebuildId">
    ///     The rebuild generation, or <see langword="null" /> for live processing.
    /// </param>
    /// <exception cref="ArgumentException">
    ///     A name or generation is blank, contains NUL or malformed UTF-16 text, or uses the reserved automatic version prefix.
    /// </exception>
    public CheckpointIdentity(string componentName, EventStreamPattern pattern, string? rebuildId = null)
        : this(componentName, pattern, rebuildId, null)
    {
    }

    CheckpointIdentity(string componentName, EventStreamPattern pattern, string? rebuildId, long? version)
    {
        _ = IdentityText.Require(componentName, nameof(componentName));
        ArgumentNullException.ThrowIfNull(pattern);

        if (rebuildId is not null)
        {
            _ = IdentityText.Require(rebuildId, nameof(rebuildId));

            if (version is null && rebuildId.StartsWith(VersionPrefix, StringComparison.Ordinal))
                throw new ArgumentException("Use ForVersion for an automatic projection generation.", nameof(rebuildId));
        }


        ComponentName = componentName;
        Pattern = pattern;
        RebuildId = rebuildId;
        Version = version;
    }

    /// <summary>Gets the stable component name.</summary>
    public string ComponentName { get; }

    /// <summary>Gets the structural stream selector.</summary>
    public EventStreamPattern Pattern { get; }

    /// <summary>Gets the rebuild generation, or null for live processing.</summary>
    public string? RebuildId { get; }

    /// <summary>Gets the ordered automatic build generation, separate from the model version.</summary>
    public long? Version { get; }

    /// <summary>Binds a tenant template or confirms that the tenant owns this fixed source.</summary>
    /// <param name="tenant">The tenant reading or processing the projection.</param>
    /// <returns>The identity for the selected tenant, with its component and generation preserved.</returns>
    /// <exception cref="ArgumentException">The tenant does not match the fixed realm.</exception>
    public CheckpointIdentity BindTenant(TenantId tenant)
    {
        if (Pattern.IsTenantTemplate)
            return new CheckpointIdentity(ComponentName, Pattern.BindTenant(tenant), RebuildId, Version);

        if (!string.Equals(Pattern.Realm, tenant.Value, StringComparison.Ordinal))
            throw new ArgumentException("The tenant does not match the configured projection source realm.", nameof(tenant));

        return this;
    }

    /// <summary>Identifies the checkpoint and data for an automatically managed projection generation.</summary>
    /// <param name="componentName">The stable projector name.</param>
    /// <param name="pattern">The event stream pattern the projector consumes.</param>
    /// <param name="version">The positive projection version.</param>
    /// <returns>The same identity that a versioned projector run uses.</returns>
    public static CheckpointIdentity ForVersion(string componentName, EventStreamPattern pattern, long version)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(version);
        return new CheckpointIdentity(componentName, pattern, VersionPrefix + version.ToString(CultureInfo.InvariantCulture), version);
    }

    internal static CheckpointIdentity FromGeneration(string componentName, EventStreamPattern pattern, string? generation)
    {
        if (generation?.StartsWith(VersionPrefix, StringComparison.Ordinal) == true &&
            long.TryParse(generation.AsSpan(VersionPrefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out var version) &&
            version > 0 && generation == VersionPrefix + version.ToString(CultureInfo.InvariantCulture))
        {
            return ForVersion(componentName, pattern, version);
        }

        return new CheckpointIdentity(componentName, pattern, generation);
    }
}
