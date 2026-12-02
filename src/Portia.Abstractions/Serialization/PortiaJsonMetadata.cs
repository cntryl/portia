using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Cntryl.Portia.Generated;

namespace Cntryl.Portia;

/// <summary>
/// The generated JSON metadata for a type, for APIs that take a <see cref="JsonTypeInfo{T}"/> directly. No
/// <c>JsonSerializerContext</c> is needed: Portia generates metadata for every type an application serializes.
/// </summary>
public static class PortiaJsonMetadata
{
    /// <summary>
    /// The metadata for <typeparamref name="T"/> under <paramref name="options"/>, or System.Text.Json's defaults when
    /// none are given. Like System.Text.Json, the first use locks the options.
    /// </summary>
    public static JsonTypeInfo<T> For<T>(JsonSerializerOptions? options = null) => PortiaJson.Info<T>(options);

    /// <summary>
    /// The resolver for all generated metadata, for options an application composes itself, for example with
    /// <c>Resolver.WithAddedModifier(...)</c> in <c>ConfigureJson</c>.
    /// </summary>
    public static IJsonTypeInfoResolver Resolver => PortiaJson.Resolver;
}
