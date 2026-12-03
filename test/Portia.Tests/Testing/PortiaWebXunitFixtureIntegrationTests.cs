using System.Net;
using System.Security.Claims;
using Cntryl.Portia.Testing;

namespace Cntryl.Portia;

/// <summary>Exercises HTTP requests against the real application on TestServer.</summary>
[Trait("Category", "DurabilityIntegration")]
public sealed class PortiaWebXunitFixtureIntegrationTests(PortiaWebXunitFixtureIntegrationTests.WebFixture web)
    : IClassFixture<PortiaWebXunitFixtureIntegrationTests.WebFixture>
{
    /// <summary>A client reaches the application's routes, served against the test's own endpoints.</summary>
    [Fact]
    public async Task ShouldReachRouteGivenClient()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var test = await web.CreateTestAsync(ct);
        using var http = test.CreateClient();

        // Act
        var body = await http.GetStringAsync("/settings", ct);

        // Assert
        Assert.Equal(test.Endpoints.CassieConnectionString, body);
    }

    /// <summary>A test user passes a policy that names the application's own authentication scheme.</summary>
    [Fact]
    public async Task ShouldAuthorizeUserGivenApplicationScheme()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var test = await web.CreateTestAsync(ct);
        using var http = test.CreateClient(new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "ada")])));

        // Act
        using var response = await http.GetAsync("/me", ct);

        // Assert
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("ada", await response.Content.ReadAsStringAsync(ct));
    }

    /// <summary>An anonymous client is challenged by the application's own scheme.</summary>
    [Fact]
    public async Task ShouldRejectAnonymousClientGivenProtectedRoute()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var test = await web.CreateTestAsync(ct);
        using var http = test.CreateClient();

        // Act
        using var response = await http.GetAsync("/me", ct);

        // Assert
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    /// <summary>A test from a fixture without TestServer cannot create an HTTP client.</summary>
    [Fact]
    public async Task ShouldRejectClientGivenNonWebFixture()
    {
        // Arrange
        await using var fixture = new HostOnlyFixture();
        await fixture.InitializeAsync();
        await using var test = await fixture.CreateTestAsync(TestContext.Current.CancellationToken);

        // Act
        var error = Record.Exception(() => test.CreateClient());

        // Assert
        Assert.IsType<InvalidOperationException>(error);
    }

    static Dictionary<string, string> Settings(ManagedTestEndpoints endpoints) =>
        new(StringComparer.Ordinal)
        {
            ["ConnectionStrings:Cassie"] = endpoints.CassieConnectionString,
            ["Fitz:Endpoint"] = endpoints.FitzEndpoint.ToString()
        };

    /// <summary>Boots the test web application on TestServer.</summary>
    public sealed class WebFixture : PortiaWebXunitFixture<Cntryl.Portia.Testing.FixtureApp.Program>
    {
        /// <inheritdoc />
        protected override int Capacity => 2;

        /// <inheritdoc />
        protected override IReadOnlyDictionary<string, string> GetSettings(ManagedTestEndpoints endpoints) => Settings(endpoints);
    }

    sealed class HostOnlyFixture : PortiaXunitFixture<Cntryl.Portia.Testing.FixtureApp.Program>
    {
        protected override int Capacity => 1;

        protected override IReadOnlyDictionary<string, string> GetSettings(ManagedTestEndpoints endpoints) => Settings(endpoints);
    }
}
