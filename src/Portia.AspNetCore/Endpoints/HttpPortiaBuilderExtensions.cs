using System.Diagnostics.CodeAnalysis;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Microsoft.OpenApi;

namespace Cntryl.Portia;

/// <summary>Explicitly activates Portia's generated HTTP and OpenAPI integration.</summary>
public static class HttpPortiaBuilderExtensions
{
    static readonly string[] Get = ["GET"];

    /// <summary>
    ///     Adds Portia's HTTP and OpenAPI services. Every generated HTTP endpoint requires them, and they let
    ///     cross-origin protection honor the application's CORS pipeline.
    /// </summary>
    /// <param name="builder">The Portia composition root.</param>
    /// <param name="configure">Optional HTTP-boundary configuration.</param>
    /// <returns>The same builder, for chaining.</returns>
    public static PortiaBuilder AddHttp(this PortiaBuilder builder, Action<PortiaHttpOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        var services = builder.Services;
        _ = configure is null
            ? services.AddOptions<PortiaHttpOptions>()
            : services.AddOptions<PortiaHttpOptions>().Configure(configure);

        if (services.Any(descriptor => descriptor.ServiceType == typeof(PortiaOpenApiMarker)))
            return builder;


        _ = services.AddSingleton<PortiaOpenApiMarker>();
        services.TryAddSingleton(provider =>
            new RequestTransportCatalog(provider.GetServices<RequestTransportRegistration>()));
        PortiaCrossOrigin.AddCorsDecisions(services);
        _ = services.AddSingleton<PortiaOpenApiDocumentCache>();
        _ = services.AddSingleton<IAdditionalOpenApiDocumentNameResolver, PortiaOpenApiDocumentNames>();
        _ = services.AddOpenApi(PortiaOpenApiOptions.DefaultDocumentName,
            options => options.OpenApiVersion = OpenApiSpecVersion.OpenApi3_1);
        _ = services.ConfigureAll<OpenApiOptions>(options =>
        {
            _ = options.AddSchemaTransformer<PortiaOpenApiSchemaTransformer>();
            _ = options.AddOperationTransformer<PortiaOpenApiOperationTransformer>();
            _ = options.AddDocumentTransformer((document, context, cancellationToken) =>
            {
                _ = cancellationToken;
                var portia = context.ApplicationServices.GetRequiredService<IOptions<PortiaHttpOptions>>().Value.OpenApi;

                if (portia.DocumentNames.Contains(context.DocumentName, StringComparer.Ordinal))
                {
                    document.Info.Title = context.ApplicationServices.GetRequiredService<IHostEnvironment>().ApplicationName;
                    document.Info.Version = context.DocumentName;
                }

                portia.ConfigureDocument?.Invoke(document);
                portia.ApplySecuritySchemes(document);
                var duplicate = document.Paths
                    .SelectMany(path => path.Value.Operations ?? [])
                    .Select(operation => operation.Value.OperationId)
                    .Where(id => !string.IsNullOrWhiteSpace(id))
                    .GroupBy(id => id, StringComparer.Ordinal)
                    .FirstOrDefault(group => group.Count() > 1);
                _ = duplicate is null
                    ? true
                    : throw new InvalidOperationException(
                        $"OpenAPI operationId '{duplicate.Key}' is duplicated; the document cannot be served.");

                if (portia.RequireDescriptions)
                {
                    PortiaOpenApiDescriptionCoverage.Validate(document);
                }

                return Task.CompletedTask;
            });
        });
        return builder;
    }

    /// <summary>Maps Portia's declared OpenAPI 3.1 documents as JSON and YAML.</summary>
    /// <param name="app">The endpoint route builder.</param>
    /// <returns>The same endpoint route builder, for chaining.</returns>
    public static IEndpointRouteBuilder MapPortiaOpenApi(this IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);

        // Request delegates keep RequestDelegateFactory out of an AOT build.
        var cache = app.ServiceProvider.GetRequiredService<PortiaOpenApiDocumentCache>();

        foreach (var name in cache.DocumentNames)
        {
            _ = app.MapMethods($"/openapi/{name}.json", Get,
                (RequestDelegate)(context => cache.WriteAsync(context, name, false))).ExcludeFromDescription();
            RequestDelegate yaml = context => cache.WriteAsync(context, name, true);
            _ = app.MapMethods($"/openapi/{name}.yml", Get, yaml).ExcludeFromDescription();
            _ = app.MapMethods($"/openapi/{name}.yaml", Get, yaml).ExcludeFromDescription();
        }

        return app;
    }

    /// <summary>Writes the configured application's OpenAPI 3.1 document as YAML without starting the app.</summary>
    /// <param name="app">The built web application after all endpoints have been mapped.</param>
    /// <param name="path">The output path, relative to the current working directory when not rooted.</param>
    /// <param name="cancellationToken">A token that cancels document generation or file writing.</param>
    /// <remarks>The first successful render fixes the document shared with the HTTP OpenAPI endpoints.</remarks>
    /// <exception cref="InvalidOperationException"><c>AddHttp()</c> was not called.</exception>
    [SuppressMessage("ApiDesign", "RS0026", Justification = "The default overload accepts one path; named exports require both document name and path.")]
    public static Task WritePortiaOpenApiYamlAsync(
        this WebApplication app,
        string path = "openapi.yml",
        CancellationToken cancellationToken = default
    ) => app.WritePortiaOpenApiYamlAsync(PortiaOpenApiOptions.DefaultDocumentName, path, cancellationToken);

    /// <summary>Writes a declared OpenAPI 3.1 document as YAML without starting the app.</summary>
    /// <param name="app">The built web application after all endpoints have been mapped.</param>
    /// <param name="documentName">The case-insensitive name of a declared document.</param>
    /// <param name="path">The output path, relative to the current working directory when not rooted.</param>
    /// <param name="cancellationToken">A token that cancels document generation or file writing.</param>
    /// <exception cref="InvalidOperationException"><c>AddHttp()</c> was not called or the document name was not declared.</exception>
    [SuppressMessage("ApiDesign", "RS0026", Justification = "The named overload requires both document name and path.")]
    public static async Task WritePortiaOpenApiYamlAsync(
        this WebApplication app,
        string documentName,
        string path,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(app);

        if (app.Services.GetService<PortiaOpenApiMarker>() is null)
        {
            throw new InvalidOperationException(
                "Writing Portia's OpenAPI YAML requires AddHttp() in the shared Portia application composition.");
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var destination = Path.GetFullPath(path);
        cancellationToken.ThrowIfCancellationRequested();
        var cache = app.Services.GetRequiredService<PortiaOpenApiDocumentCache>();
        var yaml = await cache.GetYamlAsync(documentName, () => RegisterEndpointDataSources(app), cancellationToken)
            .ConfigureAwait(false);
        var temporary = Path.Combine(Path.GetDirectoryName(destination)!, $".portia-openapi-{Guid.NewGuid():N}.tmp");
        var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096,
            FileOptions.Asynchronous);

        try
        {
            await using (stream.ConfigureAwait(false))
                await stream.WriteAsync(yaml, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            File.Move(temporary, destination, overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    static void RegisterEndpointDataSources(WebApplication app)
    {
        // The OpenAPI provider sees endpoint sources registered through routing's shared source collection.
        // Register them on a scratch builder so export works before startup without changing the app pipeline.
        var registration = new ApplicationBuilder(app.Services);
        registration.UseRouting();
        registration.UseEndpoints(endpoints =>
        {
            foreach (var dataSource in ((IEndpointRouteBuilder)app).DataSources)
                endpoints.DataSources.Add(dataSource);
        });
    }

    internal sealed class PortiaOpenApiMarker;
}
