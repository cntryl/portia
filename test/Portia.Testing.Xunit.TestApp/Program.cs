using System;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Cntryl.Portia.Testing.FixtureApp;

/// <summary>A web application booted by the xUnit fixture tests.</summary>
public sealed partial class Program
{
    /// <summary>Gets the log message written once the application is composed.</summary>
    public const string StartedMessage = "Portia test app composed";

    /// <summary>Runs the application.</summary>
    /// <param name="args">Command-line arguments, including the fixture's settings.</param>
    /// <returns>A task that completes when the application stops.</returns>
    public static async Task Main(string[] args)
    {
        var builder = WebApplication.CreateBuilder(args);
        var settings = new TestAppSettings(
            builder.Configuration["ConnectionStrings:Cassie"],
            builder.Configuration["Fitz:Endpoint"]);
        builder.Services.AddSingleton(settings);
        builder.Services.AddSingleton(TimeProvider.System);

        if (builder.Configuration.GetValue<bool>("TestApp:RequireMissingDependency"))
            builder.Services.AddSingleton<RequiresMissingDependency>();

        builder.Services.AddAuthentication(AppAuthenticationHandler.SchemeName)
            .AddScheme<AuthenticationSchemeOptions, AppAuthenticationHandler>(AppAuthenticationHandler.SchemeName, null)
            .AddScheme<AuthenticationSchemeOptions, AppAuthenticationHandler>("Other", null);
        builder.Services.AddAuthorization();
        var app = builder.Build();
        app.MapGet("/settings", (TestAppSettings current) => current.CassieConnectionString);
        app.MapGet("/me", (ClaimsPrincipal user) => user.Identity?.Name ?? string.Empty)
            .RequireAuthorization(new AuthorizeAttribute { AuthenticationSchemes = AppAuthenticationHandler.SchemeName });
        app.MapGet("/other", (ClaimsPrincipal user) => user.Identity?.Name ?? string.Empty)
            .RequireAuthorization(new AuthorizeAttribute { AuthenticationSchemes = "Other" });
        LogComposed(app.Logger);
        await app.RunAsync();
    }

    [LoggerMessage(Level = LogLevel.Information, Message = StartedMessage)]
    static partial void LogComposed(ILogger logger);
}

/// <summary>The endpoints the application read from configuration.</summary>
/// <param name="CassieConnectionString">The configured Cassie connection string.</param>
/// <param name="FitzEndpoint">The configured Fitz endpoint.</param>
public sealed record TestAppSettings(string? CassieConnectionString, string? FitzEndpoint);

/// <summary>A dependency the application never registers.</summary>
public interface IMissingDependency;

/// <summary>A service whose dependency is missing.</summary>
/// <param name="dependency">The missing dependency.</param>
public sealed class RequiresMissingDependency(IMissingDependency dependency)
{
    /// <summary>Gets the dependency.</summary>
    public IMissingDependency Dependency { get; } = dependency;
}

/// <summary>The application's own scheme, which authenticates no one.</summary>
public sealed class AppAuthenticationHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> options,
    ILoggerFactory logger,
    UrlEncoder encoder
) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    /// <summary>Gets the scheme name.</summary>
    public const string SchemeName = "App";

    /// <inheritdoc />
    protected override Task<AuthenticateResult> HandleAuthenticateAsync() => Task.FromResult(AuthenticateResult.NoResult());
}
