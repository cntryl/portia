namespace Cntryl.Portia;

/// <summary>Describes how an explicitly selected Portia request appears to MCP clients.</summary>
public sealed class McpToolOptions
{
    readonly Dictionary<string, McpJsonPropertyDescription> _propertyDescriptions = [with(StringComparer.Ordinal)];
    bool _hasConflictingDestructiveHints;
    bool _hasConflictingOpenWorldHints;

    /// <summary>Overrides the request discriminator used as the tool name.</summary>
    internal string? Name { get; private set; }

    /// <summary>Overrides the request attribute or XML summary used as the tool description.</summary>
    internal string? Description { get; private set; }

    /// <summary>Gets or sets the optional human-readable title.</summary>
    internal string? Title { get; private set; }

    /// <summary>Gets or sets whether the tool may destructively change state.</summary>
    internal bool? DestructiveHint { get; private set; }

    internal bool HasConflictingDestructiveHints => _hasConflictingDestructiveHints;

    /// <summary>Gets or sets whether repeating the same call has no additional effect.</summary>
    internal bool? IdempotentHint { get; private set; }

    /// <summary>Gets or sets whether the tool may interact with entities outside a closed domain.</summary>
    internal bool? OpenWorldHint { get; private set; }

    internal bool HasConflictingOpenWorldHints => _hasConflictingOpenWorldHints;

    internal McpVisibilityKind Access { get; private set; }

    internal Type? PolicyType { get; private set; }

    internal IReadOnlyDictionary<string, McpJsonPropertyDescription> PropertyDescriptions => _propertyDescriptions;

    /// <summary>Overrides the stable discriminator-derived tool name.</summary>
    public McpToolOptions Named(string name)
    {
        Name = string.IsNullOrWhiteSpace(name)
            ? throw new ArgumentException("A tool name cannot be empty.", nameof(name))
            : name;
        return this;
    }

    /// <summary>Overrides the request attribute or XML summary used as the model-facing description.</summary>
    public McpToolOptions DescribedAs(string description)
    {
        Description = string.IsNullOrWhiteSpace(description)
            ? throw new ArgumentException("A tool description cannot be empty.", nameof(description))
            : description;
        return this;
    }

    /// <summary>Adds a human-readable display title.</summary>
    public McpToolOptions Titled(string title)
    {
        Title = string.IsNullOrWhiteSpace(title)
            ? throw new ArgumentException("A tool title cannot be empty.", nameof(title))
            : title;
        return this;
    }

    /// <summary>Describes a request property in the generated MCP input schema.</summary>
    /// <param name="propertyName">The C# property name from the request contract.</param>
    /// <param name="description">The model-facing property description.</param>
    /// <param name="jsonName">An explicit JSON property name, when the contract uses <c>JsonPropertyName</c>.</param>
    public McpToolOptions DescribeProperty(string propertyName, string description, string? jsonName = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(propertyName);
        ArgumentException.ThrowIfNullOrWhiteSpace(description);

        if (!_propertyDescriptions.TryAdd(propertyName, new McpJsonPropertyDescription(description, jsonName)))
        {
            throw new ArgumentException($"Request property '{propertyName}' has more than one description.",
                nameof(propertyName));
        }

        return this;
    }

    /// <summary>
    /// Lists and allows the tool for authenticated callers only.
    /// </summary>
    public McpToolOptions Authenticated()
    {
        Access = McpVisibilityKind.Authenticated;
        PolicyType = null;
        return this;
    }

    /// <summary>Explicitly lists and allows the tool for anonymous callers.</summary>
    public McpToolOptions Public()
    {
        Access = McpVisibilityKind.Public;
        PolicyType = null;
        return this;
    }

    /// <summary>
    /// Lists and allows the tool only when the registered policy accepts the caller. The policy receives an
    /// <see cref="McpEntryDescriptor"/> naming this tool.
    /// </summary>
    public McpToolOptions VisibleTo<TPolicy>() where TPolicy : IMcpVisibilityPolicy
    {
        Access = McpVisibilityKind.Policy;
        PolicyType = typeof(TPolicy);
        return this;
    }

    /// <summary>Marks the tool as capable of destructive state changes.</summary>
    public McpToolOptions Destructive()
    {
        SetDestructiveHint(true);
        return this;
    }

    /// <summary>States that the tool does not perform destructive state changes.</summary>
    public McpToolOptions NonDestructive()
    {
        SetDestructiveHint(false);
        return this;
    }

    /// <summary>Marks repeated identical calls as having no additional effect.</summary>
    public McpToolOptions Idempotent()
    {
        IdempotentHint = true;
        return this;
    }

    /// <summary>Marks the tool as interacting with entities outside a closed domain.</summary>
    public McpToolOptions OpenWorld()
    {
        SetOpenWorldHint(true);
        return this;
    }

    /// <summary>States that the tool interacts only within a closed domain.</summary>
    public McpToolOptions ClosedWorld()
    {
        SetOpenWorldHint(false);
        return this;
    }

    void SetDestructiveHint(bool value)
    {
        _hasConflictingDestructiveHints |= DestructiveHint is { } current && current != value;
        DestructiveHint = value;
    }

    void SetOpenWorldHint(bool value)
    {
        _hasConflictingOpenWorldHints |= OpenWorldHint is { } current && current != value;
        OpenWorldHint = value;
    }
}

sealed record McpJsonPropertyDescription(string Description, string? JsonName);
