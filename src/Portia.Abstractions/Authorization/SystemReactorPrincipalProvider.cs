using System.Security.Claims;

namespace Cntryl.Portia;

/// <summary>Uses Portia's default system principal for reactors.</summary>
public sealed class SystemReactorPrincipalProvider : IReactorPrincipalProvider
{
    /// <inheritdoc />
    public ClaimsPrincipal GetPrincipal(string reactorName) => RequestActor.System;
}
