namespace Cntryl.Portia;

/// <summary>A named application permission and the kind of scope at which it is checked.</summary>
public sealed record RequestPermissionCheck
{
    /// <summary>Declares a permission using application-owned names.</summary>
    /// <param name="name">The permission name.</param>
    /// <param name="scope">The scope kind, such as system or account.</param>
    public RequestPermissionCheck(string name, string scope)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentException.ThrowIfNullOrWhiteSpace(scope);
        Name = name;
        Scope = scope;
    }

    /// <summary>Gets the application permission name.</summary>
    public string Name { get; }

    /// <summary>Gets the kind of scope used to check this permission.</summary>
    public string Scope { get; }
}
