using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace Cntryl.Portia.Generated;

/// <summary>How generated code describes one member.</summary>
[Flags]
[EditorBrowsable(EditorBrowsableState.Never)]
#pragma warning disable CA1711 // A flags enum named for what it describes.
public enum JsonMember
#pragma warning restore CA1711
{
    /// <summary>A settable or read-only member outside the constructor.</summary>
    None = 0,

    /// <summary>Bound through the next constructor parameter, in declaration order.</summary>
    Ctor = 1,

    /// <summary><c>required</c> or <c>[JsonRequired]</c>.</summary>
    Required = 2,

    /// <summary>A non-nullable reference type.</summary>
    NotNull = 4,

    /// <summary>A constructor parameter with a default value.</summary>
    Optional = 8,

    /// <summary>Opted in with <c>[JsonInclude]</c>, so it serializes whatever its accessibility or the field options.</summary>
    Include = 16,

    /// <summary>A field rather than a property; public fields serialize only when the options include fields.</summary>
    Field = 32,

    /// <summary>A non-public member, reachable only through <c>[JsonInclude]</c>.</summary>
    NonPublic = 64,

    /// <summary><c>[DisallowNull]</c>: null is refused on input although the type is nullable.</summary>
    DisallowNull = 128,

    /// <summary><c>[AllowNull]</c>: null is accepted on input although the type is not nullable.</summary>
    AllowNull = 256,

    /// <summary><c>[MaybeNull]</c>: the value may be null on output although the type is not nullable.</summary>
    MaybeNull = 512,

    /// <summary><c>[NotNull]</c>: the value is never null on output although the type is nullable.</summary>
    NeverNull = 1024
}

/// <summary>Collects the members and constructor parameters of one generated object description.</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public sealed class JsonMembers<T>
{
    readonly List<Func<JsonSerializerOptions, JsonPropertyInfo>> _properties = [];
    readonly List<JsonParameterInfoValues> _parameters = [];

    internal JsonMembers()
    {
    }

    /// <summary>
    /// Describes a member; a constructor-bound member also describes the constructor parameter at
    /// <paramref name="position"/>, or the next one when it is negative. A value type's setter is
    /// <paramref name="setBoxed"/>, which writes through the boxed instance System.Text.Json populates.
    /// </summary>
    public JsonMembers<T> Add<TValue>(
        string name,
        Func<T, TValue>? get,
        JsonMember member = JsonMember.None,
        string? jsonName = null,
        Action<T, TValue>? set = null,
        JsonIgnoreCondition? ignore = null,
        object? defaultValue = null,
        Func<JsonSerializerOptions, JsonConverter>? converter = null,
        int position = -1,
        Action<JsonPropertyInfo>? configure = null,
        Action<object, TValue>? setBoxed = null
    )
    {
        ArgumentNullException.ThrowIfNull(name);

        if ((member & JsonMember.Ctor) != 0)
        {
            var optional = (member & JsonMember.Optional) != 0;
            _parameters.Add(new JsonParameterInfoValues
            {
                Name = name,
                ParameterType = typeof(TValue),
                Position = position < 0 ? _parameters.Count : position,
                HasDefaultValue = optional,
                DefaultValue = optional ? defaultValue ?? default(TValue) : null,
                IsNullable = default(TValue) is null && SetNullable(member)
            });
            set ??= ConstructorBound;
        }

        _properties.Add(options =>
        {
            var property = JsonMetadataServices.CreatePropertyInfo(options, new JsonPropertyInfoValues<TValue>
            {
                IsProperty = (member & JsonMember.Field) == 0,
                IsPublic = (member & JsonMember.NonPublic) == 0,
                HasJsonInclude = (member & JsonMember.Include) != 0,
                DeclaringType = typeof(T),
                Converter = converter is null ? null : (JsonConverter<TValue>)Json.Expand<TValue>(converter(options), options),
                Getter = get is null ? null : value => get((T)value),
                Setter = setBoxed is not null ? (target, value) => setBoxed(target, value!)
                    : set is null ? null : (target, value) => set((T)target, value!),
                IgnoreCondition = ignore,
                PropertyName = name,
                JsonPropertyName = jsonName
            });

            if ((member & JsonMember.Required) != 0)
                property.IsRequired = true;

            if ((member & (JsonMember.NotNull | JsonMember.DisallowNull | JsonMember.AllowNull | JsonMember.MaybeNull | JsonMember.NeverNull)) != 0)
            {
                property.IsGetNullable = GetNullable(member);
                property.IsSetNullable = SetNullable(member);
            }

            configure?.Invoke(property);
            return property;
        });
        return this;
    }

    // System.Text.Json reads nullability from the annotation, refined by the nullability attributes.
    static bool GetNullable(JsonMember member) =>
        (member & JsonMember.MaybeNull) != 0 || (member & (JsonMember.NotNull | JsonMember.NeverNull)) == 0;

    static bool SetNullable(JsonMember member) =>
        (member & JsonMember.AllowNull) != 0 || (member & (JsonMember.NotNull | JsonMember.DisallowNull)) == 0;

    internal JsonParameterInfoValues[] Parameters() => [.. _parameters.OrderBy(static parameter => parameter.Position)];

    internal JsonPropertyInfo[] Properties(JsonSerializerOptions options)
    {
        var properties = new JsonPropertyInfo[_properties.Count];

        for (var index = 0; index < properties.Length; index++)
            properties[index] = _properties[index](options);

        return properties;
    }

    // Constructor-bound members receive their value through the constructor. System.Text.Json still requires a
    // setter on required members, so they share this no-op instead of a generated accessor each.
    static void ConstructorBound<TValue>(T target, TValue value)
    {
    }
}
