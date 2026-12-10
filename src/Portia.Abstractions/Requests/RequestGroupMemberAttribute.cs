namespace Cntryl.Portia;

/// <summary>Declares a request component role enabled when a host selects the group.</summary>
/// <typeparam name="TGroup">The feature's group marker, declared in the same assembly.</typeparam>
/// <param name="role">The role this component contributes to the group.</param>
[AttributeUsage(AttributeTargets.Class, AllowMultiple = true, Inherited = false)]
public sealed class RequestGroupMemberAttribute<TGroup>(RequestComponentRole role) : Attribute where TGroup : class
{
    /// <summary>Gets the role selected for this component.</summary>
    public RequestComponentRole Role { get; } = role;

    /// <summary>Gets or sets the stage for an authorizer. Defaults to resource access.</summary>
    public AuthorizationStage Stage { get; set; } = AuthorizationStage.ResourceAccess;

    /// <summary>Gets or sets the order for a behavior. Defaults to zero.</summary>
    public int Order { get; set; }
}
