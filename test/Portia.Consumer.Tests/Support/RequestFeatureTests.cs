using Microsoft.Extensions.DependencyInjection;

namespace Cntryl.Portia.Consumer;

public sealed class RequestFeatureTests
{
    [Fact]
    public void ShouldRejectEntireFeatureGivenConflictingAuthorizerStage()
    {
        // Arrange
        var services = new ServiceCollection();
        var portia = services.AddPortia().AddRequestAuthorizer<FeatureOneAuthorizer>();
        var before = services.ToArray();

        // Act
        var error = Record.Exception(() => portia.AddRequestFeature(feature => feature
            .AddRequestHandler<FeatureOneHandler>()
            .AddRequestAuthorizer<FeatureOneAuthorizer>(AuthorizationStage.Principal)));

        // Assert
        Assert.Contains("conflicting stages", Assert.IsType<InvalidOperationException>(error).Message);
        Assert.Equal(before, services.ToArray());
    }

    [Fact]
    public async Task ShouldDispatchOnlySelectedFeaturesGivenTwoHosts()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var first = new ApplicationFixture(builder => builder.AddFeatureOneRequests()
            .AddFeatureOneRequests()
            .AddRequestHandler<FeatureOneHandler>()
            .AddRequestAuthorizer<FeatureOneAuthorizer>(AuthorizationStage.Principal)
            .AddRequestPipelineBehavior<FeatureOneBehavior>(-20));
        await using var second = new ApplicationFixture(builder => builder.AddFeatureTwoRequests());

        // Act
        var one = await first.SendAsync(new FeatureOneRequest(10), RequestActor.System, ct);
        var denied = await first.SendAsync(new FeatureOneRequest(-1), RequestActor.System, ct);
        var extra = await first.SendAsync(new FeatureOneExtraRequest(), RequestActor.System, ct);
        var two = await second.SendAsync(new FeatureTwoRequest(10), RequestActor.System, ct);
        var unavailableFirst = await Record.ExceptionAsync(() => first.SendAsync(new FeatureTwoRequest(10), RequestActor.System, ct).AsTask());
        var unavailableSecond = await Record.ExceptionAsync(() => second.SendAsync(new FeatureOneExtraRequest(), RequestActor.System, ct).AsTask());

        // Assert
        Assert.Equal(21, one.Value);
        Assert.Equal(RequestErrorKind.Forbidden, denied.Error?.Kind);
        Assert.Equal(100, extra.Value);
        Assert.Equal(12, two.Value);
        Assert.Contains(nameof(FeatureTwoRequest), Assert.IsType<InvalidOperationException>(unavailableFirst).Message);
        Assert.Contains(nameof(FeatureOneExtraRequest), Assert.IsType<InvalidOperationException>(unavailableSecond).Message);
        var authorizer = Assert.Single(first.Services.GetServices<RequestAuthorizerRegistration>());
        Assert.Equal(AuthorizationStage.Principal, authorizer.Stage);
        Assert.Equal(typeof(FeatureOneRequest), authorizer.ScopeType);
        Assert.Single(first.Services.GetServices<RequestGuardRegistration>());
        Assert.Equal(-20, Assert.Single(first.Services.GetServices<RequestPipelineBehaviorRegistration>()).Order);
        Assert.Empty(second.Services.GetServices<RequestAuthorizerRegistration>());
        Assert.Empty(second.Services.GetServices<RequestPipelineBehaviorRegistration>());
    }

    [Fact]
    public async Task ShouldRegisterEventsFromBothAssembliesGivenOneFeatureSelection()
    {
        // Arrange
        await using var application = new ApplicationFixture(builder => builder.AddRequestFeature(static feature => feature
            .AddRequestHandler<FeatureOneHandler>()
            .AddRequestHandler<FeatureTwoHandler>()));
        var events = application.Services.GetRequiredService<DomainEventTypeCatalog>();

        // Act
        var first = events.Describe(typeof(FeatureOneObserved));
        var second = events.Describe(typeof(FeatureTwoObserved));

        // Assert
        Assert.Equal(("FeatureOneObserved", 1), first);
        Assert.Equal(("FeatureTwoObserved", 1), second);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ShouldRejectEntireFeatureGivenConflictingExplicitSelection(bool authorizer)
    {
        // Arrange
        var services = new ServiceCollection();
        var portia = services.AddPortia();
        _ = authorizer ? portia.AddRequestAuthorizer<FeatureOneAuthorizer>() : portia.AddRequestPipelineBehavior<FeatureOneBehavior>();
        var before = services.ToArray();

        // Act
        var error = Record.Exception(() => portia.AddFeatureOneRequests());

        // Assert
        Assert.Contains(authorizer ? "conflicting stages" : "conflicting orders", Assert.IsType<InvalidOperationException>(error).Message);
        Assert.Equal(before, services.ToArray());
    }

    [Fact]
    public void ShouldRejectEntireFeatureGivenComponentAlreadySelectedInConflictingRole()
    {
        // Arrange
        var services = new ServiceCollection();
        var portia = services.AddPortia().AddRequestGuard<FeatureOneAuthorizer>();
        var before = services.ToArray();

        // Act
        var error = Record.Exception(() => portia.AddFeatureOneRequests());

        // Assert
        Assert.Contains("both a request authorizer and a request guard", Assert.IsType<InvalidOperationException>(error).Message);
        Assert.Equal(before, services.ToArray());
    }

    [Fact]
    public void ShouldRejectEntireFeatureGivenConflictingHandlersWithinGroup()
    {
        // Arrange
        var feature = GeneratorCompilation.Compile("""
            using Cntryl.Portia;
            using System.Threading;
            using System.Threading.Tasks;
            public sealed record Submit : IRequest;
            public sealed class First : IRequestHandler<Submit>
            {
                public ValueTask<Result> HandleAsync(IRequestContext<Submit> context, CancellationToken ct) => default;
            }
            public sealed class Second : IRequestHandler<Submit>
            {
                public ValueTask<Result> HandleAsync(IRequestContext<Submit> context, CancellationToken ct) => default;
            }
            public static class Composition
            {
                public static void Add(PortiaBuilder builder) => builder.AddRequestFeature(static feature => feature
                    .AddRequestHandler<First>().AddRequestHandler<Second>());
            }
            """, new RegistrationCallInterceptorGenerator());
        var select = feature.GetType("Composition")!.GetMethod("Add")!.CreateDelegate<Action<PortiaBuilder>>();
        var services = new ServiceCollection();
        var portia = services.AddPortia();
        var before = services.ToArray();

        // Act
        var error = Record.Exception(() => select(portia));

        // Assert
        Assert.Contains("conflicting handlers", Assert.IsType<InvalidOperationException>(error).Message);
        Assert.Equal(before, services.ToArray());
    }

}
