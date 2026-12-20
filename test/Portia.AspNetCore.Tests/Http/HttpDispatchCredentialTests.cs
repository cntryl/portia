using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;

namespace Cntryl.Portia;

/// <summary>Only the bearer credential established by HTTP authentication can travel with a child request.</summary>
public sealed class HttpDispatchCredentialTests
{
    /// <summary>The context carries the saved request credential only when it belongs to the active authentication result.</summary>
    [Theory]
    [InlineData("matching", true)]
    [InlineData("secondary-authenticated-identity", true)]
    [InlineData("anonymous-ticket", false)]
    [InlineData("no-result", false)]
    [InlineData("different-principal", false)]
    [InlineData("different-token", false)]
    [InlineData("multiple-values", false)]
    [InlineData("no-saved-token", false)]
    public async Task ShouldInheritOnlyAuthenticatedHttpCredentialGivenExplicitParent(string scenario, bool forwarded)
    {
        // Arrange
        const string credential = "authenticated-http-fixture";
        var authenticated = new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "caller")], "test");
        var actor = scenario switch
        {
            "secondary-authenticated-identity" => new ClaimsPrincipal([new ClaimsIdentity(), authenticated]),
            "anonymous-ticket" => new ClaimsPrincipal(new ClaimsIdentity()),
            _ => new ClaimsPrincipal(authenticated)
        };
        using var services = new ServiceCollection().BuildServiceProvider();
        var http = new DefaultHttpContext { User = actor, RequestServices = services };
        http.Request.Headers.Authorization = scenario switch
        {
            "different-token" => "Bearer another-fixture",
            "multiple-values" => new[] { "Bearer " + credential, "Bearer another-fixture" },
            _ => "Bearer " + credential
        };

        if (scenario != "no-result")
        {
            var properties = new AuthenticationProperties();

            if (scenario != "no-saved-token")
                properties.StoreTokens([new AuthenticationToken { Name = "access_token", Value = credential }]);

            var principal = scenario == "different-principal" ? new ClaimsPrincipal(actor) : actor;
            var ticket = new AuthenticationTicket(principal, properties, "test");
            http.Features.Set<IAuthenticateResultFeature>(new ResultFeature
            {
                AuthenticateResult = AuthenticateResult.Success(ticket)
            });
        }

        var notice = new CapturingNotice();
        var parent = PortiaHttpBinding.CreateDispatchContext(http);
        var ct = TestContext.Current.CancellationToken;

        // Act
        await notice.PublishChildAsync(new UniversalAction(1), parent, ct: ct);

        // Assert
        Assert.Equal(forwarded ? credential : null, notice.Token);
    }

    sealed class ResultFeature : IAuthenticateResultFeature
    {
        public AuthenticateResult? AuthenticateResult { get; set; }
    }

    sealed class CapturingNotice : INoticeRequestSender
    {
        internal string? Token { get; private set; }

        public ValueTask PublishAsync<TRequest>(
            TRequest request,
            RequestNoticeOptions? options = null,
            CancellationToken ct = default
        ) where TRequest : IRequest
        {
            Token = options?.ActorToken;
            return ValueTask.CompletedTask;
        }
    }
}
