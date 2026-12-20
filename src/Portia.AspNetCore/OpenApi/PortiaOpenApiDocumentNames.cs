using Microsoft.AspNetCore.OpenApi;
using Microsoft.Extensions.Options;

namespace Cntryl.Portia;

sealed class PortiaOpenApiDocumentNames(IOptions<PortiaHttpOptions> options) : IAdditionalOpenApiDocumentNameResolver
{
    public IEnumerable<string> ResolveDocumentNames() => options.Value.OpenApi.DocumentNames;
}
