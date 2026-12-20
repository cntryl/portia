using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace Cntryl.Portia;

/// <summary>
///     Builds the serializers tests use. Source-generated metadata is per assembly, so each test project that
///     declares its own serializable types registers its context once with <see cref="Register" />; the contexts
///     declared by this library are always included.
/// </summary>
public static class TestJson
{
    static readonly Lock Gate = new();
    static readonly List<IJsonTypeInfoResolver> Registered = [];

    /// <summary>Adds a test project's generated context to the options every helper here builds.</summary>
    public static void Register(IJsonTypeInfoResolver resolver)
    {
        ArgumentNullException.ThrowIfNull(resolver);

        lock (Gate)
        {
            if (!Registered.Contains(resolver))
                Registered.Add(resolver);
        }
    }

    public static JsonSerializerOptions Options()
    {
        IJsonTypeInfoResolver[] resolvers;

        lock (Gate)
            resolvers = [.. Registered, CoreSupportJsonContext.Default];

        return new(CoreSupportJsonContext.Default.Options) { TypeInfoResolver = JsonTypeInfoResolver.Combine(resolvers) };
    }

    public static JsonDomainEventSerializer DomainSerializer(
        DomainEventTypeCatalog catalog,
        IEnumerable<IJsonDomainEventUpcaster>? upcasters = null
    ) => new(catalog, upcasters, Options());

    public static JsonRequestSerializer Serializer(params Type[] types) => Serializer(RequestTransportId.Callable, types);

    public static JsonRequestSerializer Serializer(RequestTransportId transport, params Type[] types) =>
        new(Registrations([transport], types), Options());

    public static RequestTransportCatalog Catalog(RequestTransportId transport, params Type[] types) =>
        new(Registrations([transport], types));

    public static JsonRequestSerializer ScheduleSerializer(params Type[] types) =>
        new(Registrations([RequestTransportId.Schedule, RequestTransportId.Queue], types), Options());

    public static RequestTransportCatalog ScheduleCatalog(params Type[] types) =>
        new(Registrations([RequestTransportId.Schedule, RequestTransportId.Queue], types));

    static IEnumerable<RequestTransportRegistration> Registrations(IReadOnlyList<RequestTransportId> transports, IEnumerable<Type> types) =>
        types.Select((type, index) => new RequestTransportRegistration(type, transports, Route(type, index),
            new DiscriminatorAttribute(Name(type))));

    static RequestRouteAttribute Route(Type type, int index) => type == typeof(UniversalAction)
        ? new RequestRouteAttribute("test", "shared", "action", "run")
        : type == typeof(IdentifiedCommand)
            ? new RequestRouteAttribute("test", "identity", "command", "apply")
            : type == typeof(RpcGetValue)
                ? new RequestRouteAttribute("test", "rpc", "value", "get")
                : type == typeof(RpcChangeValue)
                    ? new RequestRouteAttribute("test", "rpc", "value", "change")
                    : type == typeof(NoWorkerRegisteredPing)
                        ? new RequestRouteAttribute("portia-integration", "rpc", "no-worker-registered", "ping")
                        : new RequestRouteAttribute("test", "test", index.ToString(CultureInfo.InvariantCulture),
                            "run");

    static string Name(Type type) => type == typeof(UniversalAction) ? "test.shared.universal-action"
        : type == typeof(RpcGetValue) ? "test.rpc.get-value"
        : type == typeof(RpcChangeValue) ? "test.rpc.change-value"
        : type == typeof(NoWorkerRegisteredPing) ? "test.rpc.no-worker-registered"
        : "test." + type.Name;
}
