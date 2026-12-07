namespace Cntryl.Portia;

/// <summary>Describes why a captured projection snapshot could not establish freshness.</summary>
public enum ProjectionFreshnessDiagnostic
{
    /// <summary>No diagnostic is required because freshness evidence was established or not requested.</summary>
    None,

    /// <summary>The source progress capability or source record was unavailable.</summary>
    SourceUnavailable,

    /// <summary>The captured checkpoint's source evidence was missing or mismatched.</summary>
    SourceEvidenceMissing,

    /// <summary>The source cursor was malformed, expired, or otherwise invalid.</summary>
    InvalidSourceCursor,

    /// <summary>A tenant stream template was not bound before freshness was observed.</summary>
    TenantTemplateUnbound
}
