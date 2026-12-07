namespace Cntryl.Portia;

/// <summary>The application-owned scope at which Portia checks a request permission.</summary>
/// <param name="Kind">The non-blank scope kind.</param>
/// <param name="Id">The non-blank identity within that scope kind.</param>
public readonly record struct RequestPermissionScope(string Kind, string Id);
