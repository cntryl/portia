namespace Cntryl.Portia;

/// <summary>Declares a stable transport capability on a request contract or a transport marker interface.</summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Struct | AttributeTargets.Interface, AllowMultiple = true, Inherited = false)]
public sealed class RequestTransportAttribute(string id) : Attribute
{
    /// <summary>Gets the stable transport ID.</summary>
    public RequestTransportId Id { get; } = new(id);
}
