using System.Runtime.CompilerServices;
using System.Security.Claims;
using Microsoft.Extensions.DependencyInjection;

namespace Cntryl.Portia.Consumer;

public sealed class ExecutionLifecycleTests
{
    [Fact]
    public async Task ShouldShareImmutableActorGivenStreamingAuthorizationAndHandler()
    {
        // Arrange
        var services = new ServiceCollection();
        var handler = new Handler();
        var authorizer = new Authorizer();
        var clock = new Clock();
        _ = services.AddContracts();
        _ = services.AddSingleton(handler);
        _ = services.AddSingleton(authorizer);
        _ = services.AddSingleton<TimeProvider>(clock);
        _ = services.AddSingleton<RequestHandlerRegistration>(new StreamRequestRegistration<Query, Handler, int>());
        _ = services.AddSingleton<RequestAuthorizerRegistration>(
            new RequestAuthorizerRegistration<Query, Authorizer>());
        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        var parent = new RequestContext<Query>(new Query(), RequestActor.CreateSystem("parent"));
        var bus = scope.ServiceProvider.GetRequiredService<IRequestBus>();
        var values = new List<int>();

        // Act
        await foreach (var value in bus.StreamAsync(new Query(), parent, ct: TestContext.Current.CancellationToken))
            values.Add(value);

        // Assert
        Assert.Equal([1, 2], values);
        var context = Assert.IsAssignableFrom<IRequestContext<Query>>(handler.Context);
        Assert.Equal(authorizer.Context!.ExecutionId, context.ExecutionId);
        Assert.Same(authorizer.Context.Actor, context.Actor);
        Assert.Equal(authorizer.Context.StartedAt, context.StartedAt);
        Assert.Equal(clock.GetUtcNow(), context.StartedAt);
        Assert.Equal(parent.CorrelationId, context.CorrelationId);
        Assert.Equal(parent.CauseId, context.CausationId);
        Assert.NotEqual(parent.ExecutionId, context.ExecutionId);
        Assert.False(context.Actor.HasClaim("mutated", "yes"));
        Assert.False(parent.Actor.HasClaim("mutated", "yes"));
        _ = Assert.IsType<DirectInvocation>(context.Invocation);
    }

    [Fact]
    public void ShouldKeepIdentityEvidenceGivenPrincipalAndMutableCopiesChange()
    {
        // Arrange
        var name = new Claim("principal-name", "alice", ClaimValueTypes.String, "issuer", "upstream");
        name.Properties["source"] = "original";
        var primary = new ClaimsIdentity([name, new Claim("team-role", "operator"), new Claim("scope", "accounts")],
            "qualifier", "principal-name", "team-role");
        var anonymous = new ClaimsIdentity([new Claim("scope", "alerts")]);
        var principal = new ClaimsPrincipal([primary, anonymous]);

        // Act
        var view = new RequestDispatchContext(principal).Actor;
        primary.AddClaim(new Claim("team-role", "administrator"));
        primary.FindFirst("principal-name")!.Properties["source"] = "changed at ingress";
        var copy = view.ToClaimsPrincipal();
        ((ClaimsIdentity)copy.Identity!).FindFirst("principal-name")!.Properties["source"] = "changed in an adapter";
        copy.AddIdentity(new ClaimsIdentity([new Claim("scope", "appended")]));

        // Assert
        Assert.Equal("alice", view.Identity?.Name);
        Assert.Equal("qualifier", view.Identity?.AuthenticationType);
        Assert.True(view.Identity?.IsAuthenticated);
        Assert.Equal("team-role", view.Identity?.RoleClaimType);
        Assert.True(view.IsInRole("operator"));
        Assert.False(view.IsInRole("administrator"));
        Assert.Equal(["accounts", "alerts"], view.Claims.Where(claim => claim.Type == "scope").Select(claim => claim.Value));
        Assert.Equal(2, view.Identities.Length);
        var captured = Assert.IsType<RequestActorClaim>(view.FindFirst("principal-name"));
        Assert.Equal("issuer", captured.Issuer);
        Assert.Equal("upstream", captured.OriginalIssuer);
        Assert.Equal("original", captured.Properties["source"]);
        Assert.Equal("original", view.ToClaimsPrincipal().FindFirst("principal-name")!.Properties["source"]);
    }

    sealed class Clock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(2026, 9, 6, 12, 0, 0, TimeSpan.Zero);
    }

    sealed record Query : IStreamRequest<int>;

    sealed class Handler : IStreamRequestHandler<Query, int>
    {
        public IRequestContext<Query>? Context { get; private set; }

        public async IAsyncEnumerable<int> HandleAsync(
            IRequestContext<Query> context,
            [EnumeratorCancellation] CancellationToken ct
        )
        {
            Context = context;
            yield return 1;
            await Task.Yield();
            ct.ThrowIfCancellationRequested();
            Assert.Equal(Context.ExecutionId, context.ExecutionId);
            yield return 2;
        }
    }

    sealed class Authorizer : IRequestAuthorizer<Query>
    {
        public IRequestContext<Query>? Context { get; private set; }

        public ValueTask<Result> AuthorizeAsync(IRequestContext<Query> context, CancellationToken ct)
        {
            Context = context;
            // Mutating what this authorizer read must not reach the handler, or the caller.
            ((ClaimsIdentity)context.Actor.ToClaimsPrincipal().Identity!).AddClaim(new Claim("mutated", "yes"));
            return ValueTask.FromResult(Result.Success);
        }
    }
}
