namespace Cntryl.Portia;

/// <summary>Represents an application-defined notification delivery in runner tests.</summary>
public sealed record TestNotificationInvocation(string Route) : RequestInvocation
{
    /// <inheritdoc />
    public override string TransportName => "test-notification";

    /// <inheritdoc />
    public override RequestTraceRelationship TraceRelationship => RequestTraceRelationship.Link;
}
