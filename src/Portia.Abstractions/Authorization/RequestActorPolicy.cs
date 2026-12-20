namespace Cntryl.Portia;

/// <summary>Selects the actor evidence required by a composed request handler.</summary>
public enum RequestActorPolicy
{
    /// <summary>The request permits an anonymous actor.</summary>
    Public = 1,

    /// <summary>The request requires one authenticated actor with an issued identity.</summary>
    Authenticated = 2,

    /// <summary>The request requires a trusted system actor with an issued identity.</summary>
    System = 3
}
