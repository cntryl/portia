using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace Cntryl.Portia.Generated;

/// <summary>
/// The process-wide resolver for Portia-generated JSON metadata. Each compiled assembly registers its types from a
/// module initializer, so metadata is available wherever the assembly is loaded, with no context or registration.
/// </summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public static class PortiaJson
{
    static readonly ConcurrentDictionary<Type, Func<JsonSerializerOptions, JsonTypeInfo>> Factories = [];
    static readonly ConcurrentDictionary<Type, Func<PortiaContractMetadata>> ContractFacts = [];
    static readonly ConditionalWeakTable<JsonSerializerOptions, JsonSerializerOptions> Composed = [];

    /// <summary>Resolves every type registered by generated code, plus primitives and Portia's own value types.</summary>
    public static IJsonTypeInfoResolver Resolver { get; } = new RegistryResolver();

    // Calls that pass no options use System.Text.Json's defaults through a context, so generated writers serve them.
    static readonly JsonSerializerOptions DefaultOptions = DefaultContext.Compose();

    /// <summary>
    /// Returns options able to resolve generated metadata. As System.Text.Json does, options without a resolver get one
    /// and are locked on first use; options whose resolver the caller chose keep it, and are served from a composed copy
    /// in which that resolver keeps precedence and reflection stays the last fallback when enabled.
    /// </summary>
    public static JsonSerializerOptions Options(JsonSerializerOptions? options)
    {
        if (options is null)
            return DefaultOptions;

        if (!options.IsReadOnly)
        {
            lock (options)
                Lock(options);
        }

        return options.TypeInfoResolverChain.Contains(Resolver) || options.TypeInfoResolver is IPortiaJsonContext
            ? options
            : Composed.GetValue(options, static source => Prepare(new JsonSerializerOptions(source)));
    }

    static void Lock(JsonSerializerOptions options)
    {
        if (options.IsReadOnly)
            return;

        if (options.TypeInfoResolver is null)
            _ = Prepare(options);
        else
            options.MakeReadOnly();
    }

    /// <summary>The metadata for <typeparamref name="T"/> under <paramref name="options"/>, as generated interceptors request it.</summary>
    public static JsonTypeInfo<T> Info<T>(JsonSerializerOptions? options)
    {
        // A context may only resolve metadata against its own options. Reuse that metadata when available.
        if (options?.TypeInfoResolver is JsonSerializerContext context && ReferenceEquals(context.Options, options) &&
            options.TryGetTypeInfo(typeof(T), out var metadata))
        {
            return (JsonTypeInfo<T>)metadata;
        }

        return Options(options).GetTypeInfo<T>();
    }

    internal static void Add(Type type, Func<JsonSerializerOptions, JsonTypeInfo> factory) => _ = Factories.TryAdd(type, factory);

    internal static void AddFacts(Type type, Func<PortiaContractMetadata> facts) => _ = ContractFacts.TryAdd(type, facts);

    /// <summary>The generated contract facts for <paramref name="type"/>: descriptions, validation rules and defaults.</summary>
    internal static PortiaContractMetadata? Facts(Type type) => ContractFacts.TryGetValue(type, out var facts) ? facts() : null;

    static JsonSerializerOptions Prepare(JsonSerializerOptions options)
    {
        var explicitResolver = options.TypeInfoResolver;
        options.TypeInfoResolver = explicitResolver is not null
            ? JsonTypeInfoResolver.Combine(explicitResolver, Resolver)
            : JsonSerializer.IsReflectionEnabledByDefault && Reflection() is { } reflection
                ? JsonTypeInfoResolver.Combine(Resolver, reflection)
                : Resolver;
        options.MakeReadOnly();
        return options;
    }

    // Only reached when the application enables reflection-based serialization; the feature switch trims it otherwise.
    [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "Reflection fallback runs only when the application enables it.")]
    [UnconditionalSuppressMessage("AOT", "IL3050", Justification = "Reflection fallback runs only when the application enables it.")]
    static IJsonTypeInfoResolver? Reflection() => JsonSerializerOptions.Default.TypeInfoResolver;

    sealed class DefaultContext : JsonSerializerContext, IJsonTypeInfoResolver, IPortiaJsonContext
    {
        static readonly JsonSerializerOptions Generated = new();
        readonly IJsonTypeInfoResolver _inner;

        DefaultContext(JsonSerializerOptions options, IJsonTypeInfoResolver inner) : base(options) => _inner = inner;

        internal static JsonSerializerOptions Compose()
        {
            var options = new JsonSerializerOptions();
            var inner = JsonSerializer.IsReflectionEnabledByDefault && Reflection() is { } reflection
                ? JsonTypeInfoResolver.Combine(Resolver, reflection)
                : Resolver;
            _ = new DefaultContext(options, inner);
            options.MakeReadOnly();
            return options;
        }

        protected override JsonSerializerOptions GeneratedSerializerOptions => Generated;

        public override JsonTypeInfo? GetTypeInfo(Type type) => _inner.GetTypeInfo(type, Options);

        JsonTypeInfo? IJsonTypeInfoResolver.GetTypeInfo(Type type, JsonSerializerOptions options) => _inner.GetTypeInfo(type, options);
    }

    sealed class RegistryResolver : IJsonTypeInfoResolver
    {
        public JsonTypeInfo? GetTypeInfo(Type type, JsonSerializerOptions options) =>
            Factories.TryGetValue(type, out var factory) ? factory(options) : JsonPrimitives.Get(type, options);
    }
}

/// <summary>A context Portia composes over its registry; options it serves already resolve generated metadata.</summary>
interface IPortiaJsonContext;
