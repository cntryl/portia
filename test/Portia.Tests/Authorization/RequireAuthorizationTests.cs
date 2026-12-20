using System.Runtime.CompilerServices;
using System.Security.Claims;
using Microsoft.Extensions.Hosting;

namespace Cntryl.Portia;

/// <summary>
///     Verifies opt-in fail-closed authorization: when authorization is required, every request must be
///     protected by an applicable authorizer or a declared permission, or be explicitly allowed anonymous.
///     An unprotected request is a composition error, so it throws instead of looking like a denial.
/// </summary>
public sealed class RequireAuthorizationTests
{
    static readonly RequestAuthorizationRequirement Required = new([typeof(AnonymousQuery)]);

    /// <summary>An unprotected command throws and never reaches its handler.</summary>
    [Fact]
    public async Task ShouldRejectUnprotectedCommandAtDispatchGivenAuthorizationIsRequired()
    {
        // Arrange
        var (bus, calls) = Bus(Required);

        // Act
        var thrown = await Record.ExceptionAsync(() =>
            bus.DispatchAsync(new UnprotectedCommand(), bus.CreateContext(RequestActor.System), TestContext.Current.CancellationToken).AsTask());

        // Assert
        var error = Assert.IsType<InvalidOperationException>(thrown);
        AssertUnprotected<UnprotectedCommand>(error);
        Assert.Empty(calls);
    }

    /// <summary>An unprotected result-bearing request throws and never reaches its handler.</summary>
    [Fact]
    public async Task ShouldRejectUnprotectedQueryAtDispatchGivenAuthorizationIsRequired()
    {
        // Arrange
        var (bus, calls) = Bus(Required);

        // Act
        var thrown = await Record.ExceptionAsync(() =>
            bus.DispatchAsync(new UnprotectedQuery(), bus.CreateContext(RequestActor.System), TestContext.Current.CancellationToken).AsTask());

        // Assert
        var error = Assert.IsType<InvalidOperationException>(thrown);
        AssertUnprotected<UnprotectedQuery>(error);
        Assert.Empty(calls);
    }

    /// <summary>An unprotected stream throws before producing its first item.</summary>
    [Fact]
    public async Task ShouldRejectUnprotectedStreamBeforeFirstItemGivenAuthorizationIsRequired()
    {
        // Arrange
        var (bus, calls) = Bus(Required);

        // Act
        var items = new List<int>();

        // Assert
        var error = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await foreach (var item in bus.DispatchStreamAsync(new UnprotectedStream(),
                               bus.CreateContext(RequestActor.System), TestContext.Current.CancellationToken))
            {
                items.Add(item);
            }
        });

        AssertUnprotected<UnprotectedStream>(error);
        Assert.Empty(items);
        Assert.Empty(calls);
    }

    /// <summary>The accept-now-run-later authorization check rejects an unprotected request too.</summary>
    [Fact]
    public async Task ShouldRejectUnprotectedRequestAtAuthorizeAsyncGivenAuthorizationIsRequired()
    {
        // Arrange
        var (bus, _) = Bus(Required);

        // Act
        var thrown = await Record.ExceptionAsync(() =>
            bus.AuthorizeAsync(new UnprotectedCommand(), bus.CreateContext(RequestActor.System), TestContext.Current.CancellationToken).AsTask());

        // Assert
        var error = Assert.IsType<InvalidOperationException>(thrown);
        AssertUnprotected<UnprotectedCommand>(error);
    }

    /// <summary>A request allowed anonymous dispatches without any authorizer or permission.</summary>
    [Fact]
    public async Task ShouldDispatchAnonymousAllowedRequestGivenAuthorizationIsRequired()
    {
        // Arrange
        var (bus, calls) = Bus(Required);

        // Act
        var result = await bus.DispatchAsync(new AnonymousQuery(), bus.CreateContext(RequestActor.Anonymous), TestContext.Current.CancellationToken);

        // Assert
        Assert.True(result.IsSuccess);
        Assert.Equal(["anonymous-handler"], calls);
    }

    /// <summary>A concrete-request authorizer protects its request.</summary>
    [Fact]
    public async Task ShouldDispatchRequestProtectedByConcreteAuthorizerGivenAuthorizationIsRequired()
    {
        // Arrange
        var (bus, calls) = Bus(Required);

        // Act
        var result = await bus.DispatchAsync(new AuthorizedCommand(), bus.CreateContext(RequestActor.System), TestContext.Current.CancellationToken);

        // Assert
        Assert.True(result.IsSuccess);
        Assert.Equal(["concrete-authorizer", "authorized-handler"], calls);
    }

    /// <summary>A request-family authorizer protects every request in the family.</summary>
    [Fact]
    public async Task ShouldDispatchRequestProtectedByFamilyAuthorizerGivenAuthorizationIsRequired()
    {
        // Arrange
        var (bus, calls) = Bus(Required);

        // Act
        var result = await bus.DispatchAsync(new FamilyCommand(), bus.CreateContext(RequestActor.System), TestContext.Current.CancellationToken);

        // Assert
        Assert.True(result.IsSuccess);
        Assert.Equal(["family-authorizer", "family-handler"], calls);
    }

    /// <summary>A principal-stage authorizer scoped to every request protects every request.</summary>
    [Fact]
    public async Task ShouldProtectEveryRequestGivenPrincipalStageBaseAuthorizer()
    {
        // Arrange
        var (bus, calls) = Bus(Required,
            new RequestAuthorizerRegistration<IRequestBase, EveryRequestAuthorizer>(AuthorizationStage.Principal));

        // Act
        var result = await bus.DispatchAsync(new UnprotectedCommand(), bus.CreateContext(RequestActor.System), TestContext.Current.CancellationToken);

        // Assert
        Assert.True(result.IsSuccess);
        Assert.Equal(["every-request-authorizer", "unprotected-handler"], calls);
    }

    /// <summary>A declared permission protects its request.</summary>
    [Fact]
    public async Task ShouldDispatchPermissionProtectedRequestGivenAuthorizationIsRequired()
    {
        // Arrange
        var (bus, calls) = Bus(Required);

        // Act
        var result = await bus.DispatchAsync(new PermissionCommand(), bus.CreateContext(RequestActor.System), TestContext.Current.CancellationToken);

        // Assert
        Assert.True(result.IsSuccess);
        Assert.Equal(["permission-handler"], calls);
    }

    /// <summary>Without the requirement, an unprotected request dispatches exactly as before.</summary>
    [Fact]
    public async Task ShouldDispatchUnprotectedRequestGivenAuthorizationIsNotRequired()
    {
        // Arrange
        var (bus, calls) = Bus(null);

        // Act
        var result = await bus.DispatchAsync(new UnprotectedCommand(), bus.CreateContext(RequestActor.System), TestContext.Current.CancellationToken);

        // Assert
        Assert.True(result.IsSuccess);
        Assert.Equal(["unprotected-handler"], calls);
    }

    /// <summary>The registry exposes unprotected request types only when authorization is required.</summary>
    [Fact]
    public void ShouldExposeUnprotectedRequestTypesOnlyGivenAuthorizationIsRequired()
    {
        // Arrange
        var required = Registry(Required);

        // Act
        var optional = Registry(null);

        // Assert
        Assert.True(required.RequiresAuthorization);
        Assert.Equal(
            [
                typeof(UnprotectedCommand).FullName!, typeof(UnprotectedQuery).FullName!,
                typeof(UnprotectedStream).FullName!
            ],
            required.UnprotectedRequestTypes.Select(type => type.FullName!).Order(StringComparer.Ordinal));
        Assert.False(optional.RequiresAuthorization);
        Assert.Empty(optional.UnprotectedRequestTypes);
    }

    /// <summary>Actor-classified requests require a principal authorizer bound to their marker family.</summary>
    [Fact]
    public void ShouldRequirePrincipalActorFamilyCoverageGivenAuthorizationIsRequired()
    {
        // Arrange
        var handlers = new RequestHandlerRegistration[]
        {
            new RequestRegistration<AuthenticatedActorCommand, AuthenticatedActorHandler>(),
            new RequestRegistration<SystemActorCommand, SystemActorHandler>()
        };

        // Act
        var registry = new RequestRegistry(handlers, [], [], [], [], new RequestAuthorizationRequirement([]));

        // Assert
        Assert.Equal(new[] { typeof(AuthenticatedActorCommand), typeof(SystemActorCommand) },
            registry.MissingActorAuthorizationTypes.OrderBy(type => type.Name));
    }

    /// <summary>A concrete principal policy cannot replace actor-family coverage.</summary>
    [Fact]
    public void ShouldRequireActorFamilyPrincipalPolicyGivenConcretePrincipalPolicy()
    {
        // Arrange
        var handlers = new RequestHandlerRegistration[]
        {
            new RequestRegistration<AuthenticatedActorCommand, AuthenticatedActorHandler>()
        };
        var authorizers = new RequestAuthorizerRegistration[]
        {
            new RequestAuthorizerRegistration<AuthenticatedActorCommand, ConcreteActorPolicy>(AuthorizationStage.Principal)
        };

        // Act
        var registry = new RequestRegistry(handlers, authorizers, [], [], [], new RequestAuthorizationRequirement([]));

        // Assert
        Assert.Contains(typeof(AuthenticatedActorCommand), registry.MissingActorAuthorizationTypes);
    }

    /// <summary>A resource authorizer cannot bypass missing actor-family coverage in direct dispatch.</summary>
    [Fact]
    public async Task ShouldRefuseActorRequestBeforeHandlerGivenOnlyResourceAuthorization()
    {
        // Arrange
        var calls = new List<string>();
        var handler = new AuthenticatedActorHandler(calls);
        var registry = new RequestRegistry(
            [new RequestRegistration<AuthenticatedActorCommand, AuthenticatedActorHandler>()],
            [new RequestAuthorizerRegistration<IAuthenticatedRequest, AuthenticatedFamilyPolicy>(
                AuthorizationStage.ResourceAccess)],
            [], [], [], new RequestAuthorizationRequirement([]));
        var services = new ServiceCollection().AddSingleton(handler).BuildServiceProvider();
        var bus = new RequestBus(services, registry);

        // Act
        var thrown = await Record.ExceptionAsync(() => bus.DispatchAsync(new AuthenticatedActorCommand(),
            bus.CreateContext(RequestActor.CreateSystem("test")), TestContext.Current.CancellationToken).AsTask());

        // Assert
        Assert.IsType<InvalidOperationException>(thrown);
        Assert.Empty(calls);
    }

    /// <summary>Actor-family principal policies satisfy standard actor coverage.</summary>
    [Fact]
    public void ShouldAcceptActorFamilyPrincipalPoliciesGivenAuthorizationIsRequired()
    {
        // Arrange
        var handlers = new RequestHandlerRegistration[]
        {
            new RequestRegistration<AuthenticatedActorCommand, AuthenticatedActorHandler>(),
            new RequestRegistration<SystemActorCommand, SystemActorHandler>(),
            new RequestRegistration<PublicActorCommand, PublicActorHandler, string>()
        };
        var authorizers = new RequestAuthorizerRegistration[]
        {
            new RequestAuthorizerRegistration<IAuthenticatedRequest, AuthenticatedFamilyPolicy>(AuthorizationStage.Principal),
            new RequestAuthorizerRegistration<ISystemRequest, SystemFamilyPolicy>(AuthorizationStage.Principal)
        };

        // Act
        var registry = new RequestRegistry(handlers, authorizers, [], [], [],
            new RequestAuthorizationRequirement([typeof(global::Cntryl.Portia.IPublicRequest)]));

        // Assert
        Assert.Empty(registry.MissingActorAuthorizationTypes);
    }

    /// <summary>Opt-in actor authorization rejects unclassified and multiply classified application requests.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ShouldRejectInvalidActorClassificationGivenActorAuthorizationIsEnabled(bool requireActors)
    {
        // Arrange
        var handlers = new RequestHandlerRegistration[]
        {
            new RequestRegistration<AuthenticatedActorCommand, AuthenticatedActorHandler>(),
            new RequestRegistration<UnclassifiedActorCommand, UnclassifiedActorHandler>(),
            new RequestRegistration<ConflictingActorCommand, ConflictingActorHandler>()
        };

        // Act
        var registry = new RequestRegistry(handlers, [], [], [], [], new RequestAuthorizationRequirement([]),
            requestActorAuthorizationRequired: requireActors);

        // Assert
        Type[] expected = requireActors
            ? [typeof(ConflictingActorCommand), typeof(UnclassifiedActorCommand)]
            : [typeof(ConflictingActorCommand)];
        Assert.Equal(expected,
            registry.InvalidActorClassificationTypes.OrderBy(type => type.Name));
    }

    /// <summary>RequireAuthorization chains on the same builder.</summary>
    [Fact]
    public void ShouldReturnSameBuilderGivenRequireAuthorization()
    {
        // Arrange
        var builder = new ServiceCollection().AddPortia();

        // Act
        var returned = builder.RequireAuthorization();

        // Assert
        Assert.Same(builder, returned);
    }

    /// <summary>A composed actor policy is enforced for a request with an ordinary shape.</summary>
    [Fact]
    public async Task ShouldRequireAnIssuedActorGivenExplicitComposition()
    {
        // Arrange
        var services = new ServiceCollection();
        _ = services.AddSingleton<UnclassifiedActorHandler>();
        _ = services.AddSingleton<RequestHandlerRegistration>(
            new RequestRegistration<UnclassifiedActorCommand, UnclassifiedActorHandler>());
        _ = services.AddPortia().RequireAuthorization()
            .AddRequestActorPolicy<UnclassifiedActorCommand>(RequestActorPolicy.Authenticated);
        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        var bus = scope.ServiceProvider.GetRequiredService<IRequestBus>();
        var ct = TestContext.Current.CancellationToken;

        // Act
        var anonymous = await bus.SendAsync(new UnclassifiedActorCommand(), RequestActor.Anonymous, ct);
        var issued = await bus.SendAsync(new UnclassifiedActorCommand(), RequestActor.System, ct);

        // Assert
        Assert.Equal(RequestErrorKind.Unauthorized, anonymous.Error?.Kind);
        Assert.True(issued.IsSuccess);
    }

    /// <summary>An old system marker and an explicit public policy cannot silently widen access.</summary>
    [Fact]
    public async Task ShouldFailClosedGivenConflictingActorDeclarations()
    {
        // Arrange
        var services = new ServiceCollection();
        _ = services.AddSingleton<RequestHandlerRegistration>(
            new RequestRegistration<SystemActorCommand, SystemActorHandler>());
        _ = services.AddPortia().AddRequestActorPolicy<SystemActorCommand>(RequestActorPolicy.Public);
        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        var bus = scope.ServiceProvider.GetRequiredService<IRequestBus>();

        // Act
        var error = await Record.ExceptionAsync(async () =>
            await bus.SendAsync(new SystemActorCommand(), RequestActor.Anonymous, TestContext.Current.CancellationToken));

        // Assert
        var failure = Assert.IsType<InvalidOperationException>(error);
        Assert.Contains(nameof(SystemActorCommand), failure.Message, StringComparison.Ordinal);
        Assert.Contains("actor policy", failure.Message, StringComparison.Ordinal);
    }

    /// <summary>Request actor policy registration is idempotent and opts in to fail-closed dispatch.</summary>
    [Fact]
    public async Task ShouldRegisterRequestActorPoliciesGivenRepeatedOptIn()
    {
        // Arrange
        var services = new ServiceCollection();
        var builder = services.AddPortia();
        _ = services.AddSingleton<RequestHandlerRegistration>(
            new RequestRegistration<AuthenticatedActorCommand, AuthenticatedActorHandler>());
        _ = services.AddSingleton<RequestHandlerRegistration>(
            new RequestRegistration<SystemActorCommand, SystemActorHandler>());
        _ = services.AddSingleton<RequestHandlerRegistration>(
            new RequestRegistration<PublicActorCommand, PublicActorHandler, string>());
        _ = services.AddSingleton<PublicActorHandler>();

        // Act
        var returned = builder.RequireRequestActors().RequireRequestActors();
        using var provider = services.BuildServiceProvider();
        var registry = provider.GetRequiredService<RequestRegistry>();
        using var scope = provider.CreateScope();
        var bus = scope.ServiceProvider.GetRequiredService<IRequestBus>();
        var publicResult = await bus.DispatchAsync(new PublicActorCommand(), bus.CreateContext(RequestActor.Anonymous),
            TestContext.Current.CancellationToken);

        // Assert
        Assert.Same(builder, returned);
        Assert.True(registry.RequiresAuthorization);
        Assert.Empty(registry.InvalidActorClassificationTypes);
        Assert.Empty(registry.UnprotectedRequestTypes);
        Assert.Equal("public", publicResult.Value);
    }

    /// <summary>Public classification allows anonymous dispatch while applicable resource policy still runs.</summary>
    [Fact]
    public async Task ShouldRunPublicResourcePolicyGivenRequestActorAuthorization()
    {
        // Arrange
        var calls = new List<string>();
        var services = new ServiceCollection();
        _ = services.AddSingleton(calls);
        _ = services.AddSingleton<RequestHandlerRegistration>(
            new RequestRegistration<PublicActorCommand, PublicActorHandler, string>());
        _ = services.AddSingleton<RequestAuthorizerRegistration>(
            new RequestAuthorizerRegistration<global::Cntryl.Portia.IPublicRequest, DenyPublicActorPolicy>(
                AuthorizationStage.ResourceAccess));
        _ = services.AddSingleton<PublicActorHandler>();
        _ = services.AddSingleton<DenyPublicActorPolicy>();
        _ = services.AddPortia().RequireRequestActors();
        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        var bus = scope.ServiceProvider.GetRequiredService<IRequestBus>();

        // Act
        var result = await bus.DispatchAsync(new PublicActorCommand(), bus.CreateContext(RequestActor.Anonymous),
            TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(RequestErrorKind.Forbidden, result.Error!.Kind);
        Assert.Equal(["public-resource-policy"], calls);
    }

    /// <summary>Authenticated actor checks reject anonymous dispatch before the handler runs.</summary>
    [Fact]
    public async Task ShouldRejectAnonymousActorGivenAuthenticatedRequestFamily()
    {
        // Arrange
        var calls = new List<string>();
        var services = ActorProtectedServices(calls);
        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        var bus = scope.ServiceProvider.GetRequiredService<IRequestBus>();

        // Act
        var result = await bus.DispatchAsync(new AuthenticatedActorCommand(), bus.CreateContext(RequestActor.Anonymous),
            TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(RequestErrorKind.Unauthorized, result.Error!.Kind);
        Assert.Empty(calls);
    }

    /// <summary>System actor checks forbid an authenticated user before the handler runs.</summary>
    [Fact]
    public async Task ShouldForbidUserActorGivenSystemRequestFamily()
    {
        // Arrange
        var calls = new List<string>();
        var services = ActorProtectedServices(calls);
        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        var bus = scope.ServiceProvider.GetRequiredService<IRequestBus>();
        var user = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim(ClaimTypes.NameIdentifier, "user-1", ClaimValueTypes.String, "test-issuer")], "test"));

        // Act
        var result = await bus.DispatchAsync(new SystemActorCommand(), bus.CreateContext(user),
            TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(RequestErrorKind.Forbidden, result.Error!.Kind);
        Assert.Empty(calls);
    }

    /// <summary>System actor checks admit an attributable system principal.</summary>
    [Fact]
    public async Task ShouldDispatchSystemActorGivenSystemRequestFamily()
    {
        // Arrange
        var calls = new List<string>();
        var services = ActorProtectedServices(calls);
        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        var bus = scope.ServiceProvider.GetRequiredService<IRequestBus>();

        // Act
        var result = await bus.DispatchAsync(new SystemActorCommand(), bus.CreateContext(RequestActor.CreateSystem("worker")),
            TestContext.Current.CancellationToken);

        // Assert
        Assert.True(result.IsSuccess);
        Assert.Equal(["system-handler"], calls);
    }

    static ServiceCollection ActorProtectedServices(List<string> calls)
    {
        var services = new ServiceCollection();
        _ = services.AddSingleton(calls);
        _ = services.AddSingleton<RequestHandlerRegistration>(
            new RequestRegistration<AuthenticatedActorCommand, AuthenticatedActorHandler>());
        _ = services.AddSingleton<RequestHandlerRegistration>(
            new RequestRegistration<SystemActorCommand, SystemActorHandler>());
        _ = services.AddSingleton<AuthenticatedActorHandler>();
        _ = services.AddSingleton<SystemActorHandler>();
        _ = services.AddPortia().RequireRequestActors();
        return services;
    }

    /// <summary>A provider composed without hosting still refuses unprotected requests.</summary>
    [Fact]
    public async Task ShouldRejectUnprotectedRequestAtDispatchGivenNonHostedProvider()
    {
        // Arrange
        await using var provider = Composed(portia => portia.RequireAuthorization());
        await using var scope = provider.CreateAsyncScope();

        // Act
        var bus = scope.ServiceProvider.GetRequiredService<IRequestBus>();

        // Assert
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            bus.DispatchAsync(new UnprotectedCommand(), bus.CreateContext(RequestActor.System), TestContext.Current.CancellationToken).AsTask());

        AssertUnprotected<UnprotectedCommand>(error);
    }

    /// <summary>A request allowed anonymous at the composition root dispatches.</summary>
    [Fact]
    public async Task ShouldDispatchAnonymousAllowedRequestGivenNonHostedProvider()
    {
        // Arrange
        await using var provider = Composed(portia =>
            portia.RequireAuthorization(options => options.AllowAnonymous<AnonymousQuery>()));
        await using var scope = provider.CreateAsyncScope();
        var bus = scope.ServiceProvider.GetRequiredService<IRequestBus>();

        // Act
        var result = await bus.DispatchAsync(new AnonymousQuery(), bus.CreateContext(RequestActor.Anonymous), TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal("public", result.Value);
    }

    /// <summary>Feature assemblies can each contribute anonymous requests to the same requirement.</summary>
    [Fact]
    public async Task ShouldUnionAnonymousRequestsGivenRepeatedRequireAuthorizationCalls()
    {
        // Arrange
        await using var provider = Composed(portia => portia
            .RequireAuthorization(options => options.AllowAnonymous<AnonymousQuery>())
            .RequireAuthorization(options => options.AllowAnonymous<UnprotectedCommand>()));

        // Act
        var registry = provider.GetRequiredService<RequestRegistry>();

        // Assert
        Assert.True(registry.RequiresAuthorization);
        Assert.Empty(registry.UnprotectedRequestTypes);
    }

    /// <summary>A request family allowed anonymous covers every request in the family.</summary>
    [Fact]
    public void ShouldAllowFamilyRequestsGivenRequestFamilyAnonymous()
    {
        // Arrange
        var registry = Registry(new RequestAuthorizationRequirement([typeof(IPublicRequest)]));

        // Act
        var unprotected = registry.UnprotectedRequestTypes.Select(type => type.FullName!).Order(StringComparer.Ordinal);

        // Assert
        Assert.Equal(
            [typeof(AnonymousQuery).FullName!, typeof(UnprotectedStream).FullName!],
            unprotected);
    }

    /// <summary>Allowing every request anonymous is an explicit, supported choice.</summary>
    [Fact]
    public async Task ShouldAllowEveryRequestGivenRequestBaseAnonymous()
    {
        // Arrange
        await using var provider = Composed(portia =>
            portia.RequireAuthorization(options => options.AllowAnonymous<IRequestBase>()));

        // Act
        var registry = provider.GetRequiredService<RequestRegistry>();

        // Assert
        Assert.True(registry.RequiresAuthorization);
        Assert.Empty(registry.UnprotectedRequestTypes);
    }

    /// <summary>Shared setup may allow requests another host does not register.</summary>
    [Fact]
    public async Task ShouldIgnoreAnonymousRequestsGivenNoRegisteredHandlers()
    {
        // Arrange
        await using var provider = Composed(portia => portia.RequireAuthorization(options => options
            .AllowAnonymous<AnonymousQuery>()
            .AllowAnonymous<UnprotectedCommand>()
            .AllowAnonymous<PermissionCommand>()));

        // Act
        var registry = provider.GetRequiredService<RequestRegistry>();

        // Assert
        Assert.Empty(registry.UnprotectedRequestTypes);
    }

    /// <summary>Without RequireAuthorization the composed bus dispatches unprotected requests as before.</summary>
    [Fact]
    public async Task ShouldNotChangeDispatchGivenRequireAuthorizationIsNotCalled()
    {
        // Arrange
        await using var provider = Composed(_ => { });
        await using var scope = provider.CreateAsyncScope();
        var bus = scope.ServiceProvider.GetRequiredService<IRequestBus>();

        // Act
        var result = await bus.DispatchAsync(new UnprotectedCommand(), bus.CreateContext(RequestActor.System), TestContext.Current.CancellationToken);

        // Assert
        Assert.True(result.IsSuccess);
    }

    static ServiceProvider Composed(Action<PortiaBuilder> configure)
    {
        var services = new ServiceCollection();
        configure(services.AddPortia());
        _ = services
            .AddSingleton(new List<string>())
            .AddSingleton<RequestHandlerRegistration>(
                new RequestRegistration<UnprotectedCommand, UnprotectedCommandHandler>())
            .AddSingleton<RequestHandlerRegistration>(
                new RequestRegistration<AnonymousQuery, AnonymousQueryHandler, string>())
            .AddSingleton<UnprotectedCommandHandler>()
            .AddSingleton<AnonymousQueryHandler>();
        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
    }

    /// <summary>Hosted startup names every unprotected request type in stable order before serving.</summary>
    [Fact]
    public async Task ShouldFailHostedStartupListingTypesInOrdinalOrderGivenUnprotectedRequestTypes()
    {
        // Arrange
        using var host = Hosted(portia =>
            portia.RequireAuthorization(options => options.AllowAnonymous<AnonymousQuery>()));

        // Act
        var thrown = await Record.ExceptionAsync(() => host.StartAsync(TestContext.Current.CancellationToken));

        // Assert
        var failure = Assert.IsType<InvalidOperationException>(thrown);
        const string prefix =
            "Authorization is required, but these request types have no applicable request authorizer or [RequiresPermission]: ";
        Assert.StartsWith(prefix, failure.Message, StringComparison.Ordinal);
        Assert.Equal(
            [typeof(UnprotectedCommand).FullName!, typeof(UnprotectedStream).FullName!],
            failure.Message[prefix.Length..failure.Message.IndexOf(". ", prefix.Length, StringComparison.Ordinal)]
                .Split(", "));
        Assert.Contains("AllowAnonymous", failure.Message, StringComparison.Ordinal);
    }

    /// <summary>Hosted startup succeeds once every request is protected or allowed anonymous.</summary>
    [Fact]
    public async Task ShouldStartHostGivenEveryRequestIsProtectedOrAnonymous()
    {
        // Arrange
        using var host = Hosted(portia => portia.RequireAuthorization(options => options
            .AllowAnonymous<AnonymousQuery>()
            .AllowAnonymous<UnprotectedCommand>()
            .AllowAnonymous<UnprotectedStream>()));

        // Act
        var exception = await Record.ExceptionAsync(async () =>
        {
            await host.StartAsync(TestContext.Current.CancellationToken);
            await host.StopAsync(TestContext.Current.CancellationToken);
        });

        // Assert
        Assert.Null(exception);
    }

    /// <summary>Without RequireAuthorization hosted startup does not examine request protection.</summary>
    [Fact]
    public async Task ShouldNotValidateProtectionGivenAuthorizationIsNotRequired()
    {
        // Arrange
        using var host = Hosted(_ => { });

        // Act
        var exception = await Record.ExceptionAsync(async () =>
        {
            await host.StartAsync(TestContext.Current.CancellationToken);
            await host.StopAsync(TestContext.Current.CancellationToken);
        });

        // Assert
        Assert.Null(exception);
    }

    /// <summary>A replaced registry cannot silently switch fail-closed authorization off.</summary>
    [Fact]
    public async Task ShouldFailHostedStartupGivenAuthorizationIsRequiredButRegistryWasReplaced()
    {
        // Arrange
        var builder = Host.CreateApplicationBuilder();
        _ = builder.Services.AddSingleton(new RequestRegistry([], [], [], [], []));
        _ = builder.Services.AddPortia().RequireAuthorization();

        // Act
        using var host = builder.Build();

        // Assert
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => host.StartAsync(TestContext.Current.CancellationToken));

        Assert.Contains("RequireAuthorization()", failure.Message, StringComparison.Ordinal);
        Assert.Contains(nameof(RequestRegistry), failure.Message, StringComparison.Ordinal);
    }

    static IHost Hosted(Action<PortiaBuilder> configure)
    {
        var builder = Host.CreateApplicationBuilder();
        configure(builder.Services.AddPortia());
        _ = builder.Services
            .AddSingleton(new List<string>())
            .AddSingleton<IPermissionEvaluator>(TestPermissionEvaluator.AllowAll())
            .AddSingleton<RequestHandlerRegistration>(
                new RequestRegistration<UnprotectedCommand, UnprotectedCommandHandler>())
            .AddSingleton<RequestHandlerRegistration>(
                new StreamRequestRegistration<UnprotectedStream, UnprotectedStreamHandler, int>())
            .AddSingleton<RequestHandlerRegistration>(
                new RequestRegistration<AnonymousQuery, AnonymousQueryHandler, string>())
            .AddSingleton<RequestHandlerRegistration>(
                new RequestRegistration<AuthorizedCommand, AuthorizedCommandHandler>())
            .AddSingleton<RequestHandlerRegistration>(
                new RequestRegistration<PermissionCommand, PermissionCommandHandler>(_ => "commands:permission"))
            .AddSingleton<RequestAuthorizerRegistration>(
                new RequestAuthorizerRegistration<AuthorizedCommand, ConcreteAuthorizer>());
        return builder.Build();
    }

    static void AssertUnprotected<TRequest>(InvalidOperationException error)
    {
        Assert.Contains(typeof(TRequest).FullName!, error.Message, StringComparison.Ordinal);
        Assert.Contains("AllowAnonymous", error.Message, StringComparison.Ordinal);
    }

    static RequestRegistry Registry(
        RequestAuthorizationRequirement? requirement,
        params RequestAuthorizerRegistration[] extraAuthorizers
    ) =>
        new(
            [
                new RequestRegistration<UnprotectedCommand, UnprotectedCommandHandler>(),
                new RequestRegistration<UnprotectedQuery, UnprotectedQueryHandler, string>(),
                new StreamRequestRegistration<UnprotectedStream, UnprotectedStreamHandler, int>(),
                new RequestRegistration<AnonymousQuery, AnonymousQueryHandler, string>(),
                new RequestRegistration<AuthorizedCommand, AuthorizedCommandHandler>(),
                new RequestRegistration<FamilyCommand, FamilyCommandHandler>(),
                new RequestRegistration<PermissionCommand, PermissionCommandHandler>(_ => "commands:permission")
            ],
            [
                new RequestAuthorizerRegistration<AuthorizedCommand, ConcreteAuthorizer>(),
                new RequestAuthorizerRegistration<IAuthorizedFamily, FamilyAuthorizer>(),
                .. extraAuthorizers
            ],
            [], [], [], requirement);

    static (RequestBus Bus, List<string> Calls) Bus(
        RequestAuthorizationRequirement? requirement,
        params RequestAuthorizerRegistration[] extraAuthorizers
    )
    {
        var calls = new List<string>();
        var services = new ServiceCollection()
            .AddSingleton(calls)
            .AddSingleton<IPermissionEvaluator>(TestPermissionEvaluator.AllowAll())
            .AddSingleton<UnprotectedCommandHandler>()
            .AddSingleton<UnprotectedQueryHandler>()
            .AddSingleton<UnprotectedStreamHandler>()
            .AddSingleton<AnonymousQueryHandler>()
            .AddSingleton<AuthorizedCommandHandler>()
            .AddSingleton<FamilyCommandHandler>()
            .AddSingleton<PermissionCommandHandler>()
            .AddSingleton<ConcreteAuthorizer>()
            .AddSingleton<FamilyAuthorizer>()
            .AddSingleton<EveryRequestAuthorizer>()
            .BuildServiceProvider();
        return (new RequestBus(services, Registry(requirement, extraAuthorizers)), calls);
    }

    internal interface IAuthorizedFamily : IRequest;

    internal interface IPublicRequest : IRequestBase;

    internal sealed record AuthenticatedActorCommand : IRequest, IAuthenticatedRequest;

    internal sealed record SystemActorCommand : IRequest, ISystemRequest;

    internal sealed record PublicActorCommand : IRequest<string>, global::Cntryl.Portia.IPublicRequest;

    internal sealed record UnclassifiedActorCommand : IRequest;

    internal sealed record ConflictingActorCommand : IRequest, IAuthenticatedRequest, global::Cntryl.Portia.IPublicRequest;

    internal sealed class AuthenticatedActorHandler(List<string>? calls = null) : IRequestHandler<AuthenticatedActorCommand>
    {
        public ValueTask<Result> HandleAsync(IRequestContext<AuthenticatedActorCommand> context, CancellationToken ct)
        {
            calls?.Add("authenticated-handler");
            return ValueTask.FromResult(Result.Success);
        }
    }

    internal sealed class SystemActorHandler : IRequestHandler<SystemActorCommand>
    {
        readonly List<string>? _calls;

        public SystemActorHandler(List<string>? calls = null) => _calls = calls;

        public ValueTask<Result> HandleAsync(IRequestContext<SystemActorCommand> context, CancellationToken ct)
        {
            _calls?.Add("system-handler");
            return ValueTask.FromResult(Result.Success);
        }
    }

    internal sealed class PublicActorHandler(List<string>? calls = null) : IRequestHandler<PublicActorCommand, string>
    {
        public ValueTask<Result<string>> HandleAsync(IRequestContext<PublicActorCommand> context, CancellationToken ct)
        {
            calls?.Add("public-handler");
            return ValueTask.FromResult(Result<string>.Success("public"));
        }
    }

    internal sealed class DenyPublicActorPolicy(List<string> calls)
        : IRequestAuthorizer<global::Cntryl.Portia.IPublicRequest>
    {
        public ValueTask<Result> AuthorizeAsync(
            IRequestContext<global::Cntryl.Portia.IPublicRequest> context,
            CancellationToken ct
        )
        {
            calls.Add("public-resource-policy");
            return ValueTask.FromResult(Result.Failure(RequestError.Forbidden("Denied by the resource policy.")));
        }
    }

    internal sealed class UnclassifiedActorHandler : IRequestHandler<UnclassifiedActorCommand>
    {
        public ValueTask<Result> HandleAsync(IRequestContext<UnclassifiedActorCommand> context, CancellationToken ct) => ValueTask.FromResult(Result.Success);
    }

    internal sealed class ConflictingActorHandler : IRequestHandler<ConflictingActorCommand>
    {
        public ValueTask<Result> HandleAsync(IRequestContext<ConflictingActorCommand> context, CancellationToken ct) => ValueTask.FromResult(Result.Success);
    }

    internal sealed class AuthenticatedFamilyPolicy : IRequestAuthorizer<IAuthenticatedRequest>
    {
        public ValueTask<Result> AuthorizeAsync(IRequestContext<IAuthenticatedRequest> context, CancellationToken ct) => ValueTask.FromResult(Result.Success);
    }

    internal sealed class SystemFamilyPolicy : IRequestAuthorizer<ISystemRequest>
    {
        public ValueTask<Result> AuthorizeAsync(IRequestContext<ISystemRequest> context, CancellationToken ct) => ValueTask.FromResult(Result.Success);
    }

    internal sealed class ConcreteActorPolicy : IRequestAuthorizer<AuthenticatedActorCommand>
    {
        public ValueTask<Result> AuthorizeAsync(IRequestContext<AuthenticatedActorCommand> context, CancellationToken ct) => ValueTask.FromResult(Result.Success);
    }

    internal sealed record UnprotectedCommand : IRequest, IPublicRequest;

    internal sealed record UnprotectedQuery : IRequest<string>, IPublicRequest;

    internal sealed record UnprotectedStream : IStreamRequest<int>;

    internal sealed record AnonymousQuery : IRequest<string>;

    internal sealed record AuthorizedCommand : IRequest;

    internal sealed record FamilyCommand : IAuthorizedFamily;

    internal sealed record PermissionCommand : IRequest;

    internal sealed class UnprotectedCommandHandler(List<string> calls) : IRequestHandler<UnprotectedCommand>
    {
        public ValueTask<Result> HandleAsync(IRequestContext<UnprotectedCommand> context, CancellationToken ct)
        {
            calls.Add("unprotected-handler");
            return ValueTask.FromResult(Result.Success);
        }
    }

    internal sealed class UnprotectedQueryHandler(List<string> calls) : IRequestHandler<UnprotectedQuery, string>
    {
        public ValueTask<Result<string>> HandleAsync(IRequestContext<UnprotectedQuery> context, CancellationToken ct)
        {
            calls.Add("unprotected-query-handler");
            return ValueTask.FromResult(Result<string>.Success("value"));
        }
    }

    internal sealed class UnprotectedStreamHandler(List<string> calls) : IStreamRequestHandler<UnprotectedStream, int>
    {
        public async IAsyncEnumerable<int> HandleAsync(
            IRequestContext<UnprotectedStream> context,
            [EnumeratorCancellation] CancellationToken ct
        )
        {
            calls.Add("unprotected-stream-handler");
            yield return 1;
            await Task.CompletedTask;
        }
    }

    internal sealed class AnonymousQueryHandler(List<string> calls) : IRequestHandler<AnonymousQuery, string>
    {
        public ValueTask<Result<string>> HandleAsync(IRequestContext<AnonymousQuery> context, CancellationToken ct)
        {
            calls.Add("anonymous-handler");
            return ValueTask.FromResult(Result<string>.Success("public"));
        }
    }

    internal sealed class AuthorizedCommandHandler(List<string> calls) : IRequestHandler<AuthorizedCommand>
    {
        public ValueTask<Result> HandleAsync(IRequestContext<AuthorizedCommand> context, CancellationToken ct)
        {
            calls.Add("authorized-handler");
            return ValueTask.FromResult(Result.Success);
        }
    }

    internal sealed class FamilyCommandHandler(List<string> calls) : IRequestHandler<FamilyCommand>
    {
        public ValueTask<Result> HandleAsync(IRequestContext<FamilyCommand> context, CancellationToken ct)
        {
            calls.Add("family-handler");
            return ValueTask.FromResult(Result.Success);
        }
    }

    internal sealed class PermissionCommandHandler(List<string> calls) : IRequestHandler<PermissionCommand>
    {
        public ValueTask<Result> HandleAsync(IRequestContext<PermissionCommand> context, CancellationToken ct)
        {
            calls.Add("permission-handler");
            return ValueTask.FromResult(Result.Success);
        }
    }

    internal sealed class ConcreteAuthorizer(List<string> calls) : IRequestAuthorizer<AuthorizedCommand>
    {
        public ValueTask<Result> AuthorizeAsync(IRequestContext<AuthorizedCommand> context, CancellationToken ct)
        {
            calls.Add("concrete-authorizer");
            return ValueTask.FromResult(Result.Success);
        }
    }

    internal sealed class FamilyAuthorizer(List<string> calls) : IRequestAuthorizer<IAuthorizedFamily>
    {
        public ValueTask<Result> AuthorizeAsync(IRequestContext<IAuthorizedFamily> context, CancellationToken ct)
        {
            calls.Add("family-authorizer");
            return ValueTask.FromResult(Result.Success);
        }
    }

    internal sealed class EveryRequestAuthorizer(List<string> calls) : IRequestAuthorizer<IRequestBase>
    {
        public ValueTask<Result> AuthorizeAsync(IRequestContext<IRequestBase> context, CancellationToken ct)
        {
            calls.Add("every-request-authorizer");
            return ValueTask.FromResult(Result.Success);
        }
    }
}
