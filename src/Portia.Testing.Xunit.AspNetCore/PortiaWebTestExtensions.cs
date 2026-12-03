using System.Collections.Concurrent;
using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace Cntryl.Portia.Testing;

/// <summary>Starts an ASP.NET Core application and sends requests over TestServer.</summary>
public static class PortiaWebTestExtensions
{
    /// <summary>Starts the real web entry point on an in-memory HTTP server.</summary>
    /// <typeparam name="TProgram">A type in the application's executable assembly.</typeparam>
    /// <param name="test">The environment shared by the application's hosts.</param>
    /// <param name="name">A name unique among this test's active hosts.</param>
    /// <param name="options">Settings, content root, and service overrides for this host.</param>
    /// <param name="ct">Cancels startup. Defaults to the current xUnit test token.</param>
    public static ValueTask<PortiaTestHost> StartWebHostAsync<TProgram>(
        this PortiaTest test,
        string name,
        PortiaHostOptions? options = null,
        CancellationToken ct = default
    ) where TProgram : class
    {
        ArgumentNullException.ThrowIfNull(test);
        return test.StartHostAsync(typeof(TProgram).Assembly, name, options, ConfigureWebHost, ct);
    }

    /// <summary>Creates a client that uses the application's authentication handlers.</summary>
    /// <param name="host">A host started with <see cref="StartWebHostAsync{TProgram}" />.</param>
    public static HttpClient CreateClient(this PortiaTestHost host) => GetServer(host).CreateClient();

    /// <summary>Creates a client that authenticates as the supplied principal for one application scheme.</summary>
    /// <param name="host">A host started with <see cref="StartWebHostAsync{TProgram}" />.</param>
    /// <param name="user">The principal to authenticate as.</param>
    /// <param name="scheme">The name of an existing application scheme. Other schemes use the application's handlers.</param>
    public static async ValueTask<HttpClient> CreateClientAsAsync(this PortiaTestHost host, ClaimsPrincipal user, string scheme)
    {
        ArgumentNullException.ThrowIfNull(user);
        ArgumentException.ThrowIfNullOrWhiteSpace(scheme);
        var server = GetServer(host);
        var schemes = host.Services.GetService<IAuthenticationSchemeProvider>();
        var registered = schemes is null ? null : await schemes.GetSchemeAsync(scheme).ConfigureAwait(false);

        if (registered is null)
            throw new InvalidOperationException($"The application does not have an authentication scheme named '{scheme}'.");

        var users = host.Services.GetRequiredService<TestUsers>();
        var key = users.Add(user, registered.Name);
        var handler = new TestUserClientHandler(users, key) { InnerHandler = server.CreateHandler() };
        var client = new HttpClient(handler) { BaseAddress = server.BaseAddress };
        client.DefaultRequestHeaders.Add(TestUsers.Header, key);
        return client;
    }

    static TestServer GetServer(PortiaTestHost host)
    {
        ArgumentNullException.ThrowIfNull(host);
        return host.Services.GetService<IServer>() as TestServer
               ?? throw new InvalidOperationException("Start the application with StartWebHostAsync to create a TestServer client.");
    }

    static void ConfigureWebHost(IServiceCollection services)
    {
        services.AddSingleton<IServer, TestServer>();

        var provider = services.LastOrDefault(static descriptor =>
            descriptor.ServiceType == typeof(IAuthenticationHandlerProvider) && !descriptor.IsKeyedService);

        if (provider is null)
            return;

        // Preserve the actual application descriptor and its DI lifetime, including custom providers.

        services.Remove(provider);
        var serviceType = typeof(IAuthenticationHandlerProvider);
        var key = TestUserHandlerProvider.ApplicationKey;

        if (provider.ImplementationType is { } implementation)
            services.Add(ServiceDescriptor.DescribeKeyed(serviceType, key, implementation, provider.Lifetime));
        else if (provider.ImplementationFactory is { } factory)
            services.Add(ServiceDescriptor.DescribeKeyed(serviceType, key, (scope, _) => factory(scope), provider.Lifetime));
        else
            services.Add(ServiceDescriptor.KeyedSingleton(serviceType, key, provider.ImplementationInstance!));

        services.AddSingleton<TestUsers>();
        services.AddScoped<IAuthenticationHandlerProvider>(scope =>
            new TestUserHandlerProvider(scope.GetRequiredKeyedService<IAuthenticationHandlerProvider>(key),
                scope.GetRequiredService<TestUsers>()));
    }

    sealed class TestUserClientHandler(TestUsers users, string key) : DelegatingHandler
    {
        protected override void Dispose(bool disposing)
        {
            if (disposing)
                users.Remove(key);

            base.Dispose(disposing);
        }
    }
}

sealed class TestUsers
{
    internal const string Header = "X-Portia-Test-User";
    readonly ConcurrentDictionary<string, (string Scheme, ClaimsPrincipal User)> _users = new(StringComparer.Ordinal);

    internal string Add(ClaimsPrincipal user, string scheme)
    {
        var key = Guid.NewGuid().ToString("N");
        var identities = user.Identities.Select(identity => identity.IsAuthenticated
            ? identity.Clone()
            : new ClaimsIdentity(identity, identity.Claims, scheme, identity.NameClaimType, identity.RoleClaimType));
        _users[key] = (scheme, new ClaimsPrincipal(identities));
        return key;
    }

    internal void Remove(string key) => _users.TryRemove(key, out _);

    internal ClaimsPrincipal? Find(HttpContext context, string scheme) =>
        context.Request.Headers.TryGetValue(Header, out var key) && key.Count == 1 &&
        _users.TryGetValue(key[0]!, out var entry) && entry.Scheme == scheme ? entry.User : null;
}

sealed class TestUserHandlerProvider(IAuthenticationHandlerProvider application, TestUsers users) : IAuthenticationHandlerProvider
{
    internal static readonly object ApplicationKey = new();

    public Task<IAuthenticationHandler?> GetHandlerAsync(HttpContext context, string authenticationScheme)
    {
        if (users.Find(context, authenticationScheme) is not { } user)
            return application.GetHandlerAsync(context, authenticationScheme);

        return Task.FromResult<IAuthenticationHandler?>(new TestUserHandler(
            new ClaimsPrincipal(user.Identities.Select(static identity => identity.Clone())), authenticationScheme, context));
    }

    sealed class TestUserHandler(ClaimsPrincipal user, string scheme, HttpContext context) : IAuthenticationHandler
    {
        public Task InitializeAsync(AuthenticationScheme authenticationScheme, HttpContext httpContext) => Task.CompletedTask;

        public Task<AuthenticateResult> AuthenticateAsync() =>
            Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(user, scheme)));

        public Task ChallengeAsync(AuthenticationProperties? properties) =>
            SetStatusAsync(StatusCodes.Status401Unauthorized);

        public Task ForbidAsync(AuthenticationProperties? properties) =>
            SetStatusAsync(StatusCodes.Status403Forbidden);

        Task SetStatusAsync(int status)
        {
            context.Response.StatusCode = status;
            return Task.CompletedTask;
        }
    }
}
