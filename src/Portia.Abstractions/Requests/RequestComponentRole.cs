namespace Cntryl.Portia;

/// <summary>Selects one role declared by a request component.</summary>
public enum RequestComponentRole
{
    /// <summary>Handles requests.</summary>
    Handler,

    /// <summary>Authorizes requests at a pipeline stage.</summary>
    Authorizer,

    /// <summary>Checks requests before they execute.</summary>
    Guard,

    /// <summary>Wraps the request pipeline at the selected order.</summary>
    Behavior
}
