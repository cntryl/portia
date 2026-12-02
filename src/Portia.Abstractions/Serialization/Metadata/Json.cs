using System.Collections.Immutable;
using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace Cntryl.Portia.Generated;

/// <summary>
/// Compact builders that Portia-generated code calls to describe a type to System.Text.Json. Every builder first
/// honors a matching converter in <see cref="JsonSerializerOptions.Converters"/>, exactly as System.Text.Json does.
/// </summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public static class Json
{
    /// <summary>Registers the metadata factory for <typeparamref name="T"/> with <see cref="PortiaJson"/>.</summary>
    public static void Register<T>(Func<JsonSerializerOptions, JsonTypeInfo<T>> factory)
    {
        ArgumentNullException.ThrowIfNull(factory);
        PortiaJson.Add(typeof(T), factory);
    }

    /// <summary>Registers the contract facts (descriptions, validation rules, defaults) for <paramref name="type"/>.</summary>
    public static void Facts(Type type, Func<PortiaContractMetadata> facts)
    {
        ArgumentNullException.ThrowIfNull(type);
        ArgumentNullException.ThrowIfNull(facts);
        PortiaJson.AddFacts(type, facts);
    }

    /// <summary>
    /// An object bound through <paramref name="create"/> (constructor parameters) or <paramref name="createDefault"/>;
    /// <paramref name="configure"/> applies type-level attributes such as polymorphism or unmapped-member handling.
    /// </summary>
    public static JsonTypeInfo<T> Shape<T>(
        JsonSerializerOptions options,
        Func<object[], T>? create,
        Action<JsonMembers<T>> members,
        Func<T>? createDefault = null,
        Action<JsonTypeInfo<T>>? configure = null,
        Action<Utf8JsonWriter, T>? write = null
    ) where T : notnull
    {
        ArgumentNullException.ThrowIfNull(members);

        if (Custom<T>(options) is { } custom)
            return custom;

        var described = new JsonMembers<T>();
        members(described);
        var info = JsonMetadataServices.CreateObjectInfo(options, new JsonObjectInfoValues<T>
        {
            ObjectCreator = createDefault,
            ObjectWithParameterizedConstructorCreator = create,
            ConstructorParameterMetadataInitializer = create is null ? null : described.Parameters,
            PropertyMetadataInitializer = _ => described.Properties(options),
            SerializeHandler = write
        });

        InheritNumberHandling(info);
        configure?.Invoke(info);

        return info;
    }

    /// <summary>A type serialized by its own <c>[JsonConverter]</c>, including converter factories.</summary>
    public static JsonTypeInfo<T> Converted<T>(JsonSerializerOptions options, Func<JsonConverter> converter)
    {
        ArgumentNullException.ThrowIfNull(converter);
        return Custom<T>(options) ?? JsonMetadataServices.CreateValueInfo<T>(options, Expand<T>(converter(), options));
    }

    /// <summary>An enum without a converter attribute (numeric unless options say otherwise).</summary>
    public static JsonTypeInfo<T> Enum<T>(JsonSerializerOptions options) where T : struct, Enum =>
        Custom<T>(options) ?? JsonMetadataServices.CreateValueInfo<T>(options, JsonMetadataServices.GetEnumConverter<T>(options));

    /// <summary>A nullable value type.</summary>
    public static JsonTypeInfo<T?> Nullable<T>(JsonSerializerOptions options) where T : struct =>
        Custom<T?>(options) ?? JsonMetadataServices.CreateValueInfo<T?>(options, JsonMetadataServices.GetNullableConverter<T>(options));

    /// <summary>An array.</summary>
    public static JsonTypeInfo<T[]> Array<T>(JsonSerializerOptions options) =>
        Custom<T[]>(options) ?? InheritNumberHandling(JsonMetadataServices.CreateArrayInfo(options, new JsonCollectionInfoValues<T[]>()));

    /// <summary>A <see cref="List{T}"/>.</summary>
    public static JsonTypeInfo<List<T>> List<T>(JsonSerializerOptions options) =>
        Custom<List<T>>(options) ?? InheritNumberHandling(JsonMetadataServices.CreateListInfo<List<T>, T>(options,
            new JsonCollectionInfoValues<List<T>> { ObjectCreator = static () => [] }));

    /// <summary>A read-only sequence interface such as <see cref="IReadOnlyList{T}"/> or <see cref="IEnumerable{T}"/>.</summary>
    public static JsonTypeInfo<TCollection> Sequence<TCollection, T>(JsonSerializerOptions options) where TCollection : IEnumerable<T> =>
        Custom<TCollection>(options) ?? InheritNumberHandling(JsonMetadataServices.CreateIEnumerableInfo<TCollection, T>(options, new JsonCollectionInfoValues<TCollection>()));

    /// <summary>An <see cref="IAsyncEnumerable{T}"/>, written as a JSON array as it is produced.</summary>
    public static JsonTypeInfo<IAsyncEnumerable<T>> AsyncSequence<T>(JsonSerializerOptions options) =>
        Custom<IAsyncEnumerable<T>>(options) ?? InheritNumberHandling(JsonMetadataServices.CreateIAsyncEnumerableInfo<IAsyncEnumerable<T>, T>(options,
            new JsonCollectionInfoValues<IAsyncEnumerable<T>>()));

    /// <summary>An <see cref="ICollection{T}"/>; reading creates a <see cref="List{T}"/>.</summary>
    public static JsonTypeInfo<ICollection<T>> Collection<T>(JsonSerializerOptions options) =>
        Custom<ICollection<T>>(options) ?? InheritNumberHandling(JsonMetadataServices.CreateICollectionInfo<ICollection<T>, T>(options,
            new JsonCollectionInfoValues<ICollection<T>>()));

    /// <summary>An <see cref="IList{T}"/>; reading creates a <see cref="List{T}"/>.</summary>
    public static JsonTypeInfo<IList<T>> IndexedList<T>(JsonSerializerOptions options) =>
        Custom<IList<T>>(options) ?? InheritNumberHandling(JsonMetadataServices.CreateIListInfo<IList<T>, T>(options, new JsonCollectionInfoValues<IList<T>>()));

    /// <summary>An <see cref="ISet{T}"/>; reading creates a <see cref="HashSet{T}"/>.</summary>
    public static JsonTypeInfo<ISet<T>> SetInterface<T>(JsonSerializerOptions options) =>
        Custom<ISet<T>>(options) ?? InheritNumberHandling(JsonMetadataServices.CreateISetInfo<ISet<T>, T>(options, new JsonCollectionInfoValues<ISet<T>>()));

    /// <summary>An <see cref="IDictionary{TKey, TValue}"/>; reading creates a <see cref="Dictionary{TKey, TValue}"/>.</summary>
    public static JsonTypeInfo<IDictionary<TKey, TValue>> DictionaryInterface<TKey, TValue>(JsonSerializerOptions options) where TKey : notnull =>
        Custom<IDictionary<TKey, TValue>>(options) ??
        InheritNumberHandling(JsonMetadataServices.CreateIDictionaryInfo<IDictionary<TKey, TValue>, TKey, TValue>(options,
            new JsonCollectionInfoValues<IDictionary<TKey, TValue>>()));

    /// <summary>A <see cref="HashSet{T}"/>.</summary>
    public static JsonTypeInfo<HashSet<T>> Set<T>(JsonSerializerOptions options) =>
        Custom<HashSet<T>>(options) ?? InheritNumberHandling(JsonMetadataServices.CreateISetInfo<HashSet<T>, T>(options,
            new JsonCollectionInfoValues<HashSet<T>> { ObjectCreator = static () => [] }));

    /// <summary>An <see cref="ImmutableArray{T}"/>.</summary>
    public static JsonTypeInfo<ImmutableArray<T>> ImmutableArray<T>(JsonSerializerOptions options) =>
        Custom<ImmutableArray<T>>(options) ?? InheritNumberHandling(JsonMetadataServices.CreateImmutableEnumerableInfo<ImmutableArray<T>, T>(options,
            new JsonCollectionInfoValues<ImmutableArray<T>>(), static items => System.Collections.Immutable.ImmutableArray.CreateRange(items)));

    /// <summary>A <see cref="Dictionary{TKey, TValue}"/>.</summary>
    public static JsonTypeInfo<Dictionary<TKey, TValue>> Dictionary<TKey, TValue>(JsonSerializerOptions options) where TKey : notnull =>
        Custom<Dictionary<TKey, TValue>>(options) ?? InheritNumberHandling(JsonMetadataServices.CreateDictionaryInfo<Dictionary<TKey, TValue>, TKey, TValue>(options,
            new JsonCollectionInfoValues<Dictionary<TKey, TValue>> { ObjectCreator = static () => [] }));

    /// <summary>An <see cref="IReadOnlyDictionary{TKey, TValue}"/>.</summary>
    public static JsonTypeInfo<IReadOnlyDictionary<TKey, TValue>> ReadOnlyDictionary<TKey, TValue>(JsonSerializerOptions options) where TKey : notnull =>
        Custom<IReadOnlyDictionary<TKey, TValue>>(options) ??
        InheritNumberHandling(JsonMetadataServices.CreateIReadOnlyDictionaryInfo<IReadOnlyDictionary<TKey, TValue>, TKey, TValue>(options,
            new JsonCollectionInfoValues<IReadOnlyDictionary<TKey, TValue>>()));

    static JsonTypeInfo<T> InheritNumberHandling<T>(JsonTypeInfo<T> info)
    {
        // The source-generation builders default to a type-level Strict override. Clear it so
        // System.Text.Json applies its normal member, type, and options precedence.
        info.NumberHandling = null;

        // Keep the generated writer eligible when the serving context supports a fast path.
        if (info.Options.TypeInfoResolver is JsonSerializerContext context)
            info.OriginatingResolver = context;

        return info;
    }

    /// <summary>
    /// A generated fast-path writer bound to <paramref name="options"/>. <paramref name="names"/> holds, per written member,
    /// its CLR name and its explicit JSON name (or null); the names are encoded once with the options' naming policy,
    /// exactly as System.Text.Json names the members. System.Text.Json calls the writer only when the options are
    /// compatible with the context that serves them, and otherwise writes from the metadata with the same result.
    /// </summary>
    public static Action<Utf8JsonWriter, T> Writer<T>(
        JsonSerializerOptions options,
        Action<Utf8JsonWriter, T, JsonEncodedText[], JsonSerializerOptions> write,
        params string?[] names
    )
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(write);
        ArgumentNullException.ThrowIfNull(names);
        var policy = options.PropertyNamingPolicy;
        var encoded = new JsonEncodedText[names.Length / 2];

        for (var index = 0; index < encoded.Length; index++)
        {
            var name = names[index * 2]!;
            encoded[index] = JsonEncodedText.Encode(names[index * 2 + 1] ?? policy?.ConvertName(name) ?? name, options.Encoder);
        }

        return (writer, value) => write(writer, value, encoded, options);
    }

    /// <summary>Writes a named member whose type a generated writer does not write inline, through its metadata.</summary>
    public static void Member<T>(Utf8JsonWriter writer, JsonEncodedText name, T value, JsonSerializerOptions options)
    {
        ArgumentNullException.ThrowIfNull(writer);
        writer.WritePropertyName(name);
        Value(writer, value, options);
    }

    /// <summary>Writes a value whose type a generated writer does not write inline, through its metadata.</summary>
    public static void Value<T>(Utf8JsonWriter writer, T value, JsonSerializerOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        JsonSerializer.Serialize(writer, value, options.GetTypeInfo<T>());
    }

    /// <summary>A member converter for <typeparamref name="T"/> applied to a nullable member, as System.Text.Json applies it.</summary>
    public static JsonConverter NullableOf<T>(JsonConverter converter, JsonSerializerOptions options) where T : struct
    {
        ArgumentNullException.ThrowIfNull(converter);
        return JsonMetadataServices.GetNullableConverter(JsonMetadataServices.CreateValueInfo<T>(options, Expand<T>(converter, options)));
    }

    internal static JsonTypeInfo<T>? Custom<T>(JsonSerializerOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        foreach (var converter in options.Converters)
        {
            if (converter.CanConvert(typeof(T)))
                return JsonMetadataServices.CreateValueInfo<T>(options, Expand<T>(converter, options));
        }

        return null;
    }

    internal static JsonConverter Expand<T>(JsonConverter converter, JsonSerializerOptions options) =>
        converter is JsonConverterFactory factory
            ? factory.CreateConverter(typeof(T), options) ?? throw new InvalidOperationException(
                $"The converter factory '{factory.GetType()}' returned no converter for '{typeof(T)}'.")
            : converter;
}
