using System.Text.Json;

namespace Cntryl.Portia;

static class TestJson
{
    public static JsonSerializerOptions Options() => new(CassieTestJsonContext.Default.Options);

    public static JsonDomainEventSerializer DomainSerializer(
        DomainEventTypeCatalog catalog,
        IEnumerable<IJsonDomainEventUpcaster>? upcasters = null
    ) => new(catalog, upcasters, Options());
}
