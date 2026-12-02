namespace Cntryl.Portia;

/// <summary>
/// One type's generated JSON registration. Everything is text, so an unchanged declaration compares equal and its
/// output is reused; <see cref="Refs"/> names the types its members need.
/// </summary>
sealed record JsonShape(string Name, string Group, string Registration, string[] Accessors, string[] Refs, bool Seed)
{
    public bool Equals(JsonShape? other) => other is not null && Name == other.Name && Group == other.Group &&
                                             Registration == other.Registration && Seed == other.Seed &&
                                             Accessors.SequenceEqual(other.Accessors) && Refs.SequenceEqual(other.Refs);

    public override int GetHashCode() => StringComparer.Ordinal.GetHashCode(Name) ^ Registration.Length;
}

/// <summary>What one type declaration contributes: its own shape and the constructed or external types it reaches.</summary>
sealed record JsonDeclaration(JsonShape[] Shapes)
{
    public static readonly JsonDeclaration Empty = new([]);

    /// <summary>The interceptor, when this is a serializer call rather than a type declaration.</summary>
    public JsonCall? Call { get; init; }

    public bool Equals(JsonDeclaration? other) => other is not null && Shapes.SequenceEqual(other.Shapes) && Equals(Call, other.Call);

    public override int GetHashCode() => Shapes.Length;
}

/// <summary>The registrations emitted into one generated file.</summary>
sealed record JsonFile(string Group, string[] Registrations, string[] Accessors)
{
    public bool Equals(JsonFile? other) => other is not null && Group == other.Group &&
                                           Registrations.SequenceEqual(other.Registrations) &&
                                           Accessors.SequenceEqual(other.Accessors);

    public override int GetHashCode() => StringComparer.Ordinal.GetHashCode(Group);
}
