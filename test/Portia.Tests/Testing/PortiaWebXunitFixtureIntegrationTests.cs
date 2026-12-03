using System.Net;
using System.Security.Claims;
using Cntryl.Portia.Testing.FixtureApp;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;

namespace Cntryl.Portia;

/// <summary>Tests HTTP hosting with the real authentication provider and opt-in impersonation.</summary>
public sealed class PortiaWebXunitFixtureIntegrationTests(PortiaXunitFixture fixture)
{
    /// <summary>A plain client reaches the host's custom authentication provider.</summary>
    [Fact]
    public async Task ShouldPreserveCustomProviderGivenPlainClient()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var test = await fixture.CreateTestAsync(new PortiaTestOptions { UseFitz = false }, ct);
        await using var api = await test.StartWebHostAsync<Program>("api", WebOptions(), ct);
        using var plain = api.CreateClient();

        // Act
        var user = await plain.GetStringAsync("/me", ct);

        // Assert
        Assert.Equal("application user", user);
    }

    /// <summary>Impersonation only intercepts the explicitly named scheme.</summary>
    [Fact]
    public async Task ShouldPreserveOtherSchemesGivenImpersonatingClient()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var test = await fixture.CreateTestAsync(new PortiaTestOptions { UseFitz = false }, ct);
        await using var api = await test.StartWebHostAsync<Program>("api", WebOptions(), ct);
        var principal = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "ada")]));
        using var ada = await api.CreateClientAsAsync(principal, AppAuthenticationHandler.SchemeName);

        // Act
        var name = await ada.GetStringAsync("/me", ct);
        var other = await ada.GetStringAsync("/other", ct);

        // Assert
        Assert.Equal("ada", name);
        Assert.Equal("application user", other);
    }

    /// <summary>Allows unauthenticated requests to be rejected by the application's scheme.</summary>
    [Fact]
    public async Task ShouldRejectAnonymousGivenPlainClient()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var test = await fixture.CreateTestAsync(new PortiaTestOptions { UseFitz = false }, ct);
        await using var api = await test.StartWebHostAsync<Program>("api", ct: ct);
        using var plain = api.CreateClient();

        // Act
        using var response = await plain.GetAsync("/me", ct);

        // Assert
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    static PortiaHostOptions WebOptions() => new()
    {
        ConfigureServices = services => services.AddScoped<IAuthenticationHandlerProvider, AppProvider>()
    };

    sealed class AppProvider : IAuthenticationHandlerProvider
    {
        public Task<IAuthenticationHandler?> GetHandlerAsync(HttpContext context, string authenticationScheme) =>
            Task.FromResult<IAuthenticationHandler?>(new ApplicationUser(authenticationScheme));
    }

    sealed class ApplicationUser(string scheme) : IAuthenticationHandler
    {
        public Task InitializeAsync(AuthenticationScheme authenticationScheme, HttpContext context) => Task.CompletedTask;
        public Task ChallengeAsync(AuthenticationProperties? properties) => Task.CompletedTask;
        public Task ForbidAsync(AuthenticationProperties? properties) => Task.CompletedTask;
        public Task<AuthenticateResult> AuthenticateAsync()
        {
            var user = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "application user")], scheme));
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(user, scheme)));
        }
    }
}
