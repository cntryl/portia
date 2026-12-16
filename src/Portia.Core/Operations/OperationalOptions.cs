namespace Cntryl.Portia;

/// <summary>Configures retained evidence and recovery limits.</summary>
public sealed class OperationalOptions
{
    /// <summary>Gets or sets the immutable plan lifetime; defaults to five minutes.</summary>
    public TimeSpan RepairPlanLifetime { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>Gets or sets whether the actor who previewed a plan may approve it.</summary>
    public bool RequireDifferentRepairApprover { get; set; }

    /// <summary>Gets or sets completed evidence retention.</summary>
    public TimeSpan CompletedRecordRetention { get; set; } = TimeSpan.FromDays(30);

    /// <summary>
    /// Gets or sets how long to retain detailed evidence for a blocked incident. Null keeps the
    /// evidence while the incident is unresolved. A configured lifetime also releases the detailed
    /// evidence on resolution. Expiration keeps the block and its last confirmed checkpoint.
    /// </summary>
    public TimeSpan? IncidentEvidenceRetention { get; set; }

    /// <summary>Gets or sets the maximum extra metadata observations per attempt.</summary>
    public int MaxTraceEntries { get; set; } = 128;

    /// <summary>Gets or sets the delay while required operational persistence is unavailable.</summary>
    public TimeSpan JournalRetryDelay { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>Gets or sets the exact journal scopes that produce and dispatch block notifications.</summary>
    public IReadOnlyCollection<OperationalScope> BlockNotificationScopes { get; set; } = [];

    internal void Validate()
    {
        ArgumentNullException.ThrowIfNull(BlockNotificationScopes);

        foreach (var scope in BlockNotificationScopes)
        {
            ArgumentNullException.ThrowIfNull(scope);
            scope.Validate();
        }

        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(RepairPlanLifetime, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(CompletedRecordRetention, TimeSpan.Zero);

        if (IncidentEvidenceRetention is { } retention)
            ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(retention, TimeSpan.Zero);

        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(MaxTraceEntries);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(JournalRetryDelay, TimeSpan.Zero);
    }
}
