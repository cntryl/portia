using Microsoft.CodeAnalysis;

namespace Cntryl.Portia;

static class RequestTransportAttributes
{
    public static IEnumerable<AttributeData> On(INamedTypeSymbol request) =>
        request.GetAttributes().Concat(request.AllInterfaces.SelectMany(static type => type.GetAttributes()))
            .Where(static attribute => SymbolNames.Is(attribute, "Cntryl.Portia.RequestTransportAttribute"));
}
