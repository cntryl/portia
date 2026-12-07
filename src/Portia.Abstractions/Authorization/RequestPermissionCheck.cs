namespace Cntryl.Portia;

/// <summary>A named application permission and the scope kinds at which it may be checked.</summary>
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

    RequestPermissionCheck(string name, IReadOnlyList<string> allowedScopeKinds)
    {
        Name = name;
        AllowedScopeKinds = allowedScopeKinds;
    }

    /// <summary>Gets the application permission name.</summary>
    public string Name { get; }

    /// <summary>Gets the fixed scope kind, or null if the kind is resolved from the record.</summary>
    public string? Scope { get; }

    /// <summary>Gets the permitted record scope kinds in ordinal order, or an empty list for a fixed scope.</summary>
    public IReadOnlyList<string> AllowedScopeKinds { get; } = [];

    /// <summary>Declares a permission checked at the scope stored on the requested record.</summary>
    /// <param name="name">The permission name.</param>
    /// <param name="allowedScopeKinds">One or more distinct scope kinds. Portia compares kinds ordinally.</param>
    /// <returns>The record-scoped permission declaration.</returns>
    public static RequestPermissionCheck ForRecord(string name, params string[] allowedScopeKinds)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(allowedScopeKinds);

        if (allowedScopeKinds.Length == 0)
            throw new ArgumentException("Declare at least one record scope kind.", nameof(allowedScopeKinds));

        var kinds = allowedScopeKinds.ToArray();
        Array.Sort(kinds, StringComparer.Ordinal);

        for (var i = 0; i < kinds.Length; i++)
        {
            if (string.IsNullOrWhiteSpace(kinds[i]) || (i > 0 && kinds[i - 1] == kinds[i]))
                throw new ArgumentException("Record scope kinds must be distinct and non-blank.", nameof(allowedScopeKinds));
        }

        return new RequestPermissionCheck(name, Array.AsReadOnly(kinds));
    }

    /// <inheritdoc />
    public bool Equals(RequestPermissionCheck? other) =>
        other is not null && Name == other.Name && Scope == other.Scope &&
        AllowedScopeKinds.SequenceEqual(other.AllowedScopeKinds, StringComparer.Ordinal);

    /// <inheritdoc />
    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(Name, StringComparer.Ordinal);
        hash.Add(Scope, StringComparer.Ordinal);

        foreach (var kind in AllowedScopeKinds)
            hash.Add(kind, StringComparer.Ordinal);

        return hash.ToHashCode();
    }
}
