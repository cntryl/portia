using System.Collections.Concurrent;
using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;

namespace Cntryl.Portia.Testing;

/// <summary>An xUnit v3 assembly fixture that boots the real web application on TestServer for each test.</summary>
/// <typeparam name="TProgram">A type in the application's entry-point assembly, usually <c>Program</c>.</typeparam>
/// <remarks>Send requests with <see cref="PortiaWebTestExtensions.CreateClient" />.</remarks>
public abstract class PortiaWebXunitFixture<TProgram> : PortiaXunitFixture<TProgram>
    where TProgram : class
{
    internal override void ConfigureTestHost(IHostBuilder builder) =>
        builder.ConfigureServices(static services =>
        {
            services.AddSingleton<IServer, TestServer>();
            services.AddSingleton<TestUsers>();

            if (!services.Any(static service => service.ServiceType == typeof(IAuthenticationHandlerProvider)))
                services.AddAuthentication();

            services.AddAuthentication().AddScheme<AuthenticationSchemeOptions, AnonymousHandler>(TestUsers.Scheme, null);
            services.PostConfigure<AuthenticationOptions>(static options =>
            {
                if (options.DefaultScheme is null && options.DefaultAuthenticateScheme is null)
                    options.DefaultScheme = TestUsers.Scheme;
            });
            services.RemoveAll<IAuthenticationHandlerProvider>();
            services.AddScoped<IAuthenticationHandlerProvider, TestUserHandlerProvider>();
        });
}

/// <summary>Sends HTTP requests to a test's application.</summary>
public static class PortiaWebTestExtensions
{
    /// <summary>Creates a client for the test's in-memory server.</summary>
    /// <param name="test">A test created by a <see cref="PortiaWebXunitFixture{TProgram}" />.</param>
    /// <param name="user">The user every request is authenticated as, through any scheme the application
    /// uses; <see langword="null" /> sends anonymous requests that the application's own schemes handle.</param>
    /// <returns>A client; dispose it when done.</returns>
    public static HttpClient CreateClient(this PortiaTest test, ClaimsPrincipal? user = null)
    {
        ArgumentNullException.ThrowIfNull(test);
        var server = test.Services.GetService<IServer>() as TestServer
                     ?? throw new InvalidOperationException("Create the test from a PortiaWebXunitFixture to send HTTP requests.");
        var client = server.CreateClient();

        if (user is not null)
            client.DefaultRequestHeaders.Add(TestUsers.Header, test.Services.GetRequiredService<TestUsers>().Add(user));

        return client;
    }
}

/// <summary>Users that test clients act as, keyed by an opaque per-client value.</summary>
sealed class TestUsers
{
    internal const string Scheme = "Portia.Test";
    internal const string Header = "X-Portia-Test-User";
    readonly ConcurrentDictionary<string, ClaimsPrincipal> _users = new(StringComparer.Ordinal);

    internal string Add(ClaimsPrincipal user)
    {
        var key = Guid.NewGuid().ToString("N");
        _users[key] = user;
        return key;
    }

    internal ClaimsPrincipal? Find(HttpContext context) =>
        context.Request.Headers.TryGetValue(Header, out var key) && _users.TryGetValue(key.ToString(), out var user) ? user : null;
}

/// <summary>Answers every scheme with the test user when a request carries one, so policies naming
/// the application's own schemes still pass; other requests reach the application's handlers.</summary>
sealed class TestUserHandlerProvider(IAuthenticationSchemeProvider schemes, TestUsers users) : IAuthenticationHandlerProvider
{
    readonly AuthenticationHandlerProvider _application = new(schemes);

    public async Task<IAuthenticationHandler?> GetHandlerAsync(HttpContext context, string authenticationScheme)
    {
        if (users.Find(context) is not { } user)
            return await _application.GetHandlerAsync(context, authenticationScheme).ConfigureAwait(false);

        var scheme = await schemes.GetSchemeAsync(authenticationScheme).ConfigureAwait(false);
        return scheme is null ? null : new TestUserHandler(user, scheme);
    }

    sealed class TestUserHandler(ClaimsPrincipal user, AuthenticationScheme scheme) : IAuthenticationHandler
    {
        HttpContext? _context;

        public Task InitializeAsync(AuthenticationScheme authenticationScheme, HttpContext context)
        {
            _context = context;
            return Task.CompletedTask;
        }

        public Task<AuthenticateResult> AuthenticateAsync()
        {
            // A principal built without an authentication type is anonymous; treat the test user as signed in.
            var identities = user.Identities.Select(identity => identity.IsAuthenticated
                ? identity
                : new ClaimsIdentity(identity, identity.Claims, scheme.Name, identity.NameClaimType, identity.RoleClaimType));
            var principal = new ClaimsPrincipal(identities);
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(principal, scheme.Name)));
        }

        public Task ChallengeAsync(AuthenticationProperties? properties)
        {
            _context!.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return Task.CompletedTask;
        }

        public Task ForbidAsync(AuthenticationProperties? properties)
        {
            _context!.Response.StatusCode = StatusCodes.Status403Forbidden;
            return Task.CompletedTask;
        }
    }
}

/// <summary>The fallback scheme for applications without one; it authenticates no one.</summary>
sealed class AnonymousHandler(
    Microsoft.Extensions.Options.IOptionsMonitor<AuthenticationSchemeOptions> options,
    Microsoft.Extensions.Logging.ILoggerFactory logger,
    System.Text.Encodings.Web.UrlEncoder encoder
) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    protected override Task<AuthenticateResult> HandleAuthenticateAsync() => Task.FromResult(AuthenticateResult.NoResult());
}
