using System.Globalization;
using Microsoft.Extensions.DependencyInjection;

namespace Cntryl.Portia.Consumer;

public sealed class RequestGroupTests
{
    [Fact]
    public async Task ShouldDispatchOnlySelectedGroupsGivenTwoHosts()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var first = new ApplicationFixture(builder => builder.AddRequestGroup<FeatureOneRequests>()
            .AddRequestGroup<FeatureOneRequests>()
            .AddRequestHandler<FeatureOneHandler>()
            .AddRequestAuthorizer<FeatureOneAuthorizer>(AuthorizationStage.Principal)
            .AddRequestPipelineBehavior<FeatureOneBehavior>(-20));
        await using var second = new ApplicationFixture(builder => builder.AddRequestGroup<FeatureTwoRequests>());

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

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ShouldRejectEntireGroupGivenConflictingExplicitSelection(bool authorizer)
    {
        // Arrange
        var services = new ServiceCollection();
        var portia = services.AddPortia();
        _ = authorizer ? portia.AddRequestAuthorizer<FeatureOneAuthorizer>() : portia.AddRequestPipelineBehavior<FeatureOneBehavior>();
        var before = services.ToArray();

        // Act
        var error = Record.Exception(() => portia.AddRequestGroup<FeatureOneRequests>());

        // Assert
        Assert.Contains(authorizer ? "conflicting stages" : "conflicting orders", Assert.IsType<InvalidOperationException>(error).Message);
        Assert.Equal(before, services.ToArray());
    }

    [Fact]
    public void ShouldRejectEntireGroupGivenComponentAlreadySelectedInConflictingRole()
    {
        // Arrange
        var services = new ServiceCollection();
        var portia = services.AddPortia().AddRequestGuard<FeatureOneAuthorizer>();
        var before = services.ToArray();

        // Act
        var error = Record.Exception(() => portia.AddRequestGroup<FeatureOneRequests>());

        // Assert
        Assert.Contains("both a request authorizer and a request guard", Assert.IsType<InvalidOperationException>(error).Message);
        Assert.Equal(before, services.ToArray());
    }

    [Fact]
    public void ShouldRejectEntireGroupGivenConflictingHandlersWithinGroup()
    {
        // Arrange
        var feature = GeneratorCompilation.Compile("""
            using Cntryl.Portia;
            using System.Threading;
            using System.Threading.Tasks;
            public sealed record Submit : IRequest;
            public sealed class Orders;
            [RequestGroupMember<Orders>(RequestComponentRole.Handler)]
            public sealed class First : IRequestHandler<Submit>
            {
                public ValueTask<Result> HandleAsync(IRequestContext<Submit> context, CancellationToken ct) => default;
            }
            [RequestGroupMember<Orders>(RequestComponentRole.Handler)]
            public sealed class Second : IRequestHandler<Submit>
            {
                public ValueTask<Result> HandleAsync(IRequestContext<Submit> context, CancellationToken ct) => default;
            }
            public static class Composition
            {
                public static void Add(PortiaBuilder builder) => builder.AddRequestGroup<Orders>();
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

    [Theory]
    [InlineData("RequestComponentRole.Authorizer", "does not implement")]
    [InlineData("RequestComponentRole.Handler, Stage = AuthorizationStage.Principal", "only authorizers")]
    [InlineData("RequestComponentRole.Handler, Order = 1", "only behaviors")]
    public void ShouldDiagnoseInvalidGroupMemberGivenInvalidRoleOrSettings(string declaration, string reason)
    {
        // Arrange
        var source = $$"""
            using System.Threading;
            using System.Threading.Tasks;
            using Cntryl.Portia;
            public sealed class Orders;
            public sealed record Submit : IRequest;
            [RequestGroupMember<Orders>({{declaration}})]
            public sealed class SubmitHandler : IRequestHandler<Submit>
            {
                public ValueTask<Result> HandleAsync(IRequestContext<Submit> context, CancellationToken ct) => default;
            }
            """;

        // Act
        var diagnostics = GeneratorCompilation.Diagnostics(source, new RegistrationCallInterceptorGenerator());

        // Assert
        var invalid = Assert.Single(diagnostics, diagnostic => diagnostic.Id == "PORTIA018");
        Assert.Contains(reason, invalid.GetMessage(CultureInfo.InvariantCulture), StringComparison.OrdinalIgnoreCase);
    }
}
