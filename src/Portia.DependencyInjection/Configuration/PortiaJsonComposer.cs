using System.Text.Json;
using System.Text.Json.Serialization;

namespace Cntryl.Portia;

sealed class PortiaJsonComposer
{
    readonly List<Action<JsonSerializerOptions>> _configuration = [];

    readonly List<Func<JsonSerializerOptions, JsonSerializerContext>> _contexts =
        [static options => new PortiaCoreJsonContext(options)];

    readonly HashSet<Type> _roots = [];

    internal void Configure(Action<JsonSerializerOptions> configure) => _configuration.Add(configure);
    internal void AddContext(Func<JsonSerializerOptions, JsonSerializerContext> factory) => _contexts.Add(factory);
    internal void AddRoot(Type type) => _ = _roots.Add(type);

    internal JsonSerializerOptions Build(PortiaContractMetadataRegistry contracts)
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web)
        { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };

        foreach (var configure in _configuration)
            configure(options);

        foreach (var factory in _contexts)
            options.TypeInfoResolverChain.Add(factory(new JsonSerializerOptions(options)));

        // Every assembly's generated metadata registers itself when the assembly loads.
        options.TypeInfoResolverChain.Add(Generated.PortiaJson.Resolver);

        _ = new PortiaJsonDescriptionResolver(options, contracts);
        options.MakeReadOnly();

        var missing = _roots.Where(type => !options.TryGetTypeInfo(type, out _))
            .OrderBy(type => type.FullName, StringComparer.Ordinal).ToArray();

        return missing.Length == 0
            ? options
            : throw new InvalidOperationException(
                $"Portia JSON metadata is missing for: {string.Join(", ", missing.Select(type => type.FullName ?? type.Name))}.");
    }
}
