namespace Cntryl.Portia;

/// <summary>The freshness established by sampling a projection's source at its captured checkpoint.</summary>
public enum ProjectionFreshnessStatus
{
    /// <summary>Available evidence does not establish how current the snapshot is.</summary>
    Unknown,

    /// <summary>No unread work remained at the time of the sample.</summary>
    CaughtUp,

    /// <summary>The source was ahead of the captured checkpoint at the time of the sample.</summary>
    Behind
}
