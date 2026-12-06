using System.Collections.ObjectModel;

namespace Cntryl.Portia;

/// <summary>Declares the permission checks Portia enforces for a request.</summary>
/// <typeparam name="TRequest">The request or request family.</typeparam>
public sealed class RequestPermissionPolicy<TRequest>
    where TRequest : IRequestBase
{
    readonly Func<TRequest, string?>? _select;

    internal IReadOnlyList<RequestPermissionCheck> Permissions { get; } = [];
    internal string? Selector { get; }
    internal IReadOnlyDictionary<string, IReadOnlyList<RequestPermissionCheck>>? Cases { get; }

    /// <summary>Declares the same permission checks for every request instance.</summary>
    /// <param name="permissions">One or more application permission checks.</param>
    public RequestPermissionPolicy(params RequestPermissionCheck[] permissions) =>
        Permissions = Snapshot(permissions);

    /// <summary>Declares the permission checks for each supported selector value.</summary>
    /// <param name="selector">The application-visible wire name of the selector.</param>
    /// <param name="select">Reads its string value from the request.</param>
    /// <param name="cases">The supported values and their permissions. Values are compared ordinally.</param>
    /// <remarks>A request with an unsupported value is rejected before the authorizer runs.</remarks>
    public RequestPermissionPolicy(
        string selector,
        Func<TRequest, string?> select,
        IReadOnlyDictionary<string, RequestPermissionCheck[]> cases
    )
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(selector);
        ArgumentNullException.ThrowIfNull(select);
        ArgumentNullException.ThrowIfNull(cases);

        if (cases.Count == 0)
            throw new ArgumentException("Declare at least one permission case.", nameof(cases));

        var copy = new SortedDictionary<string, IReadOnlyList<RequestPermissionCheck>>(StringComparer.Ordinal);

        foreach (var (value, permissions) in cases)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(value);
            copy.Add(value, Snapshot(permissions));
        }

        Selector = selector;
        _select = select;
        Cases = new ReadOnlyDictionary<string, IReadOnlyList<RequestPermissionCheck>>(copy);
    }

    /// <summary>Gets the checks selected for the request, or null for an unsupported selector value.</summary>
    /// <param name="request">The request whose policy applies.</param>
    /// <returns>The read-only list of required checks.</returns>
    public IReadOnlyList<RequestPermissionCheck>? Select(TRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (Cases is null)
            return Permissions;

        return _select!(request) is { } value ? Cases.GetValueOrDefault(value) : null;
    }

    static ReadOnlyCollection<RequestPermissionCheck> Snapshot(RequestPermissionCheck[] permissions)
    {
        ArgumentNullException.ThrowIfNull(permissions);

        if (permissions.Length == 0 || permissions.Any(static permission => permission is null))
            throw new ArgumentException("Declare one or more non-null permissions.", nameof(permissions));

        return Array.AsReadOnly(permissions.ToArray());
    }
}
