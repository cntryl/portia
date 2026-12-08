// These fixtures deliberately bind a concrete projection store to exercise the store contract itself.
#pragma warning disable PORTIA112

using Microsoft.Extensions.Hosting;

namespace Cntryl.Portia;

/// <summary>
///     Verifies the composition conflicts Portia refuses rather than resolving by registration order.
///     Two handlers for one request, one authorizer claiming two stages, one behavior claiming two
///     orders, or two components claiming one workload name are all cases where picking a winner would
///     work in development and behave differently in production, depending on which assembly happened
///     to register first. Each is a fail-fast, and each also has a benign twin that must still compose.
/// </summary>
public sealed class RegistrationConflictTests
{
    /// <summary>
    ///     Verifies that two different handlers for one request type are refused by the registry, naming
    ///     both, rather than the last registration silently winning.
    /// </summary>
    [Fact]
    public void ShouldRejectRegistryCompositionGivenTwoHandlersForOneRequest()
    {
        // Arrange
        RequestHandlerRegistration[] handlers =
        [
            new RequestRegistration<UniversalAction, UniversalActionHandler>(),
            new RequestRegistration<UniversalAction, SecondUniversalActionHandler>()
        ];

        // Act
        var error = Record.Exception(() => new RequestRegistry(handlers, [], [], []));

        // Assert
        _ = Assert.IsType<InvalidOperationException>(error);
        Assert.Contains("conflicting handlers", error.Message, StringComparison.Ordinal);
        Assert.Contains(nameof(UniversalActionHandler), error.Message, StringComparison.Ordinal);
        Assert.Contains(nameof(SecondUniversalActionHandler), error.Message, StringComparison.Ordinal);
    }

    /// <summary>
    ///     Verifies that one handler registered for both unary shapes of one request is refused: only one
    ///     registration can serve a request type, so the other shape would silently stop dispatching.
    /// </summary>
    [Fact]
    public void ShouldRejectRegistryCompositionGivenOneRequestRegisteredWithTwoShapes()
    {
        // Arrange
        RequestHandlerRegistration[] handlers =
        [
            new RequestRegistration<TwoShapeRequest, TwoShapeRequestHandler>(),
            new RequestRegistration<TwoShapeRequest, TwoShapeRequestHandler, int>()
        ];

        // Act
        var error = Record.Exception(() => new RequestRegistry(handlers, [], [], []));

        // Assert
        _ = Assert.IsType<InvalidOperationException>(error);
        Assert.Contains(typeof(TwoShapeRequest).FullName!, error.Message, StringComparison.Ordinal);
        Assert.Contains("IRequest<System.Int32>", error.Message, StringComparison.Ordinal);
    }

    /// <summary>
    ///     Verifies that one type cannot be both a request authorizer and a request guard: authorization
    ///     and preflight are separate responsibilities that run at different lifecycle phases.
    /// </summary>
    [Fact]
    public void ShouldRejectRegistrationGivenTypeRegisteredAsBothAuthorizerAndGuard()
    {
        // Arrange
        var handlers = new[] { new RequestRegistration<UniversalAction, UniversalActionHandler>() };
        var authorizers = new[] { new RequestAuthorizerRegistration<UniversalAction, DualRoleComponent>() };
        var guards = new[] { new RequestGuardRegistration<UniversalAction, DualRoleComponent>() };

        // Act
        var error = Record.Exception(() => new RequestRegistry(handlers, authorizers, [], guards, []));

        // Assert
        _ = Assert.IsType<InvalidOperationException>(error);
        Assert.Contains(typeof(DualRoleComponent).FullName!, error.Message, StringComparison.Ordinal);
        Assert.Contains("request authorizer", error.Message, StringComparison.Ordinal);
        Assert.Contains("request guard", error.Message, StringComparison.Ordinal);
    }

    /// <summary>
    ///     Verifies that the same handler registered twice is not a conflict — a feature assembly whose
    ///     registrations are composed more than once must still start.
    /// </summary>
    [Fact]
    public void ShouldAcceptRegistrationGivenOneHandlerRegisteredTwice()
    {
        // Arrange
        RequestHandlerRegistration[] handlers =
        [
            new RequestRegistration<UniversalAction, UniversalActionHandler>(),
            new RequestRegistration<UniversalAction, UniversalActionHandler>()
        ];

        // Act
        var registry = new RequestRegistry(handlers, [], [], []);

        // Assert
        Assert.NotNull(registry);
    }

    /// <summary>Equivalent transport metadata composes idempotently at every runtime boundary.</summary>
    [Fact]
    public void ShouldAcceptRegistrationGivenEquivalentTransportDescriptors()
    {
        // Arrange
        var first = Transport();
        var second = Transport();
        var services = new ServiceCollection();

        _ = services.AddPortia().AddGeneratedRequest(first).AddGeneratedRequest(second);
        var registry = new RequestRegistry([], [], [], [first, second]);

        // Act
        var catalog = new RequestTransportCatalog([first, second]);

        // Assert
        _ = Assert.Single(services, item =>
            item.ImplementationInstance is RequestTransportRegistration registration &&
            registration.RequestType == typeof(TransportConflictRequest));
        Assert.NotNull(registry);
        Assert.Same(first, catalog.Get(typeof(TransportConflictRequest)));
    }

    /// <summary>Conflicting transport metadata fails before the builder mutates the service collection.</summary>
    [Fact]
    public void ShouldRejectRegistrationGivenConflictingTransportDescriptors()
    {
        // Arrange
        var services = new ServiceCollection();
        var builder = services.AddPortia().AddGeneratedRequest(Transport());

        // Act
        var count = services.Count;

        // Assert
        var error = Assert.Throws<InvalidOperationException>(() =>
            builder.AddGeneratedRequest(Transport("different")));

        Assert.Contains("conflicting transport descriptors", error.Message, StringComparison.Ordinal);
        Assert.Contains(nameof(TransportConflictRequest), error.Message, StringComparison.Ordinal);
        Assert.Equal(count, services.Count);
    }

    /// <summary>The registry rejects conflicting transport metadata independently of registration order.</summary>
    /// <param name="reverse">Whether the conflicting descriptor arrives first.</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ShouldRejectRegistryCompositionGivenConflictingTransportDescriptors(bool reverse)
    {
        // Arrange
        var first = Transport();
        var second = Transport(discriminator: "different");

        // Act
        RequestTransportRegistration[] requests = reverse ? [second, first] : [first, second];

        // Assert
        var error = Assert.Throws<InvalidOperationException>(() => new RequestRegistry([], [], [], requests));

        Assert.Contains("conflicting transport descriptors", error.Message, StringComparison.Ordinal);
        Assert.Contains(nameof(TransportConflictRequest), error.Message, StringComparison.Ordinal);
    }

    /// <summary>
    ///     Verifies that an authorization stage outside the defined set is refused at composition. An
    ///     undefined stage would sort into an arbitrary position around the declarative permission check,
    ///     which is the one ordering the request pipeline actually depends on.
    /// </summary>
    [Fact]
    public void ShouldRejectRegistryCompositionGivenUndefinedAuthorizationStage()
    {
        // Arrange
        RequestAuthorizerRegistration[] authorizers =
            [new RequestAuthorizerRegistration<UniversalAction, UniversalActionAuthorizer>((AuthorizationStage)42)];

        // Act
        var error = Record.Exception(() => new RequestRegistry([], authorizers, [], []));

        // Assert
        _ = Assert.IsType<ArgumentOutOfRangeException>(error);
        Assert.Contains("defined authorization stage", error.Message, StringComparison.Ordinal);
    }

    /// <summary>
    ///     Verifies that the builder refuses an undefined stage at the point of registration too, so the
    ///     mistake is reported where it was made rather than at startup.
    /// </summary>
    [Fact]
    public void ShouldRejectRegistrationGivenUndefinedAuthorizationStage()
    {
        // Arrange
        var services = new ServiceCollection();
        var builder = services.AddPortia();

        // Act
        var count = services.Count;

        // Assert
        _ = Assert.Throws<ArgumentOutOfRangeException>(() => builder.AddGeneratedAuthorizer(
            new RequestAuthorizerRegistration<UniversalAction, UniversalActionAuthorizer>((AuthorizationStage)42)));

        Assert.Equal(count, services.Count);
    }

    /// <summary>
    ///     Verifies that one authorizer cannot be registered at two different stages, and that
    ///     re-registering it at the same stage is accepted.
    /// </summary>
    /// <param name="conflicting">Whether the second registration names a different stage.</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ShouldRejectOnlyConflictingStagesGivenAuthorizerRegistrations(bool conflicting)
    {
        // Arrange
        var services = new ServiceCollection();
        var builder = services.AddPortia()
            .AddGeneratedAuthorizer(new RequestAuthorizerRegistration<UniversalAction, UniversalActionAuthorizer>());

        // Act
        var second = new RequestAuthorizerRegistration<UniversalAction, UniversalActionAuthorizer>(
            conflicting ? AuthorizationStage.Principal : AuthorizationStage.ResourceAccess);

        // Assert
        if (conflicting)
        {
            var error = Assert.Throws<InvalidOperationException>(() => builder.AddGeneratedAuthorizer(second));
            Assert.Contains("conflicting stages", error.Message, StringComparison.Ordinal);
        }
        else
        {
            _ = builder.AddGeneratedAuthorizer(second);
            _ = Assert.Single(services, item => item.ServiceType == typeof(RequestAuthorizerRegistration));
        }
    }

    /// <summary>
    ///     Verifies the same rule for the registry, which composes whatever reached the container: one
    ///     authorizer at two stages is refused there too, naming the authorizer.
    /// </summary>
    [Fact]
    public void ShouldRejectRegistryCompositionGivenConflictingAuthorizerStages()
    {
        // Arrange
        RequestAuthorizerRegistration[] authorizers =
        [
            new RequestAuthorizerRegistration<UniversalAction, UniversalActionAuthorizer>(
                AuthorizationStage.Principal),
            new RequestAuthorizerRegistration<UniversalAction, UniversalActionAuthorizer>()
        ];

        // Act
        var error = Record.Exception(() => new RequestRegistry([], authorizers, [], []));

        // Assert
        _ = Assert.IsType<InvalidOperationException>(error);
        Assert.Contains("conflicting stages", error.Message, StringComparison.Ordinal);
        Assert.Contains(nameof(UniversalActionAuthorizer), error.Message, StringComparison.Ordinal);
    }

    /// <summary>
    ///     Verifies that one behavior cannot claim two positions in the pipeline, and that repeating the
    ///     same order composes. Order decides what wraps what, so an arbitrary winner would silently
    ///     change which behavior sees a short-circuit.
    /// </summary>
    /// <param name="conflicting">Whether the second registration names a different order.</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ShouldRejectOnlyConflictingOrdersGivenBehaviorRegistrations(bool conflicting)
    {
        // Arrange
        var services = new ServiceCollection();
        var builder = services.AddPortia()
            .AddGeneratedBehavior(new RequestPipelineBehaviorRegistration<UniversalAction, CountingBehavior>(5));

        // Act
        var second = new RequestPipelineBehaviorRegistration<UniversalAction, CountingBehavior>(conflicting ? 6 : 5);

        // Assert
        if (conflicting)
        {
            var error = Assert.Throws<InvalidOperationException>(() => builder.AddGeneratedBehavior(second));
            Assert.Contains("conflicting orders", error.Message, StringComparison.Ordinal);
        }
        else
        {
            _ = builder.AddGeneratedBehavior(second);
            _ = Assert.Single(services, item => item.ServiceType == typeof(RequestPipelineBehaviorRegistration));
        }
    }

    /// <summary>
    ///     Verifies the registry refuses conflicting behavior orders as well, naming the behavior.
    /// </summary>
    [Fact]
    public void ShouldRejectRegistryCompositionGivenConflictingBehaviorOrders()
    {
        // Arrange
        RequestPipelineBehaviorRegistration[] behaviors =
        [
            new RequestPipelineBehaviorRegistration<UniversalAction, CountingBehavior>(1),
            new RequestPipelineBehaviorRegistration<UniversalAction, CountingBehavior>(2)
        ];

        // Act
        var error = Record.Exception(() => new RequestRegistry([], [], behaviors, []));

        // Assert
        _ = Assert.IsType<InvalidOperationException>(error);
        Assert.Contains("conflicting orders", error.Message, StringComparison.Ordinal);
        Assert.Contains(nameof(CountingBehavior), error.Message, StringComparison.Ordinal);
    }

    /// <summary>
    ///     Verifies that two different components cannot claim one workload name. The name is the
    ///     component's checkpoint identity, so sharing it would silently make two projectors resume from
    ///     each other's progress — the same hazard workload naming already guards against elsewhere.
    /// </summary>
    [Fact]
    public void ShouldRejectRegistrationGivenTwoComponentsClaimingOneWorkloadName()
    {
        // Arrange
        var services = new ServiceCollection();

        // Act
        var builder = services.AddPortia()
            .AddTestProjector<WelcomeProjector>("shared", WelcomeProjector.Source);

        // Assert
        var error = Assert.Throws<InvalidOperationException>(() =>
            builder.AddTestProjector<TestProjector>("shared", TestProjector.Source));

        Assert.Contains("Conflicting workload registration", error.Message, StringComparison.Ordinal);
        Assert.Contains("shared", error.Message, StringComparison.Ordinal);
        _ = Assert.Single(services, item => item.ServiceType == typeof(WorkloadRegistration));
    }

    /// <summary>
    ///     Verifies that two components with distinct names compose, so the rule above bounds collisions
    ///     rather than the number of components one application can host.
    /// </summary>
    [Fact]
    public void ShouldAcceptRegistrationGivenTwoComponentsWithDistinctWorkloadNames()
    {
        // Arrange
        var services = new ServiceCollection();

        // Act
        _ = services.AddPortia()
            .AddTestProjector<WelcomeProjector>("first", WelcomeProjector.Source)
            .AddTestProjector<TestProjector>("second", TestProjector.Source);

        // Assert
        Assert.Equal(2, services.Count(item => item.ServiceType == typeof(WorkloadRegistration)));
    }

    /// <summary>
    ///     Verifies that an abstract component is refused at registration. The generic constraint admits
    ///     one — an abstract projector is still a projector — but nothing can construct it, so accepting
    ///     the registration would produce a workload that fails only once the host first starts it.
    /// </summary>
    [Fact]
    public void ShouldRejectRegistrationGivenAbstractComponent()
    {
        // Arrange
        var services = new ServiceCollection();

        // Act
        var builder = services.AddPortia();

        // Assert
        var error = Assert.Throws<ArgumentException>(() =>
            builder.AddTestProjector<AbstractProjector>("AbstractProjector", AbstractProjector.Source));

        Assert.Contains("concrete, closed component type", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(services, item => item.ServiceType == typeof(WorkloadRegistration));
    }

    /// <summary>Repeated composition with the same store registration is idempotent.</summary>
    [Fact]
    public void ShouldAcceptRegistrationGivenRepeatedTypedProjector()
    {
        // Arrange
        var services = new ServiceCollection();
        var builder = services.AddPortia();
        var pattern = EventStreamPattern.ForPattern("test", "repeated");
        _ = builder.AddProjectionStore<IProjectionStore, InMemoryProjectionStore>("repeated")
            .AddProjector<RepeatedProjector>("repeated", pattern);

        // Act
        var error = Record.Exception(() =>
            builder.AddProjectionStore<IProjectionStore, InMemoryProjectionStore>("repeated")
                .AddProjector<RepeatedProjector>("repeated", pattern));

        // Assert
        Assert.Null(error);
        _ = Assert.Single(services, item => item.ServiceType == typeof(WorkloadRegistration));
    }

    /// <summary>Changing the bound store contract conflicts even for the same projector.</summary>
    [Fact]
    public void ShouldRejectRegistrationGivenDifferentStoreType()
    {
        // Arrange
        var builder = new ServiceCollection().AddPortia();
        var pattern = EventStreamPattern.ForPattern("test", "repeated");
        _ = builder.AddProjectionStore<IProjectionStore, InMemoryProjectionStore>("repeated")
            .AddProjector<RepeatedProjector>("repeated", pattern);

        // Act
        var error = Record.Exception(() =>
            builder.AddProjectionStore<IProjectionStore, AlternativeProjectionStore>("repeated"));

        // Assert
        Assert.Contains("already has a projection store registration",
            Assert.IsType<InvalidOperationException>(error).Message, StringComparison.Ordinal);
    }

    /// <summary>A projector name cannot be bound to a different source.</summary>
    [Fact]
    public void ShouldRejectRegistrationGivenDifferentStoreKey()
    {
        // Arrange
        var builder = new ServiceCollection().AddPortia();
        var pattern = EventStreamPattern.ForPattern("test", "repeated");
        _ = builder.AddProjectionStore<IProjectionStore, InMemoryProjectionStore>("repeated")
            .AddProjector<RepeatedProjector>("repeated", pattern);

        // Act
        var error = Record.Exception(() =>
            builder.AddProjector<RepeatedProjector>(
                "repeated", EventStreamPattern.ForPattern("test", "different")));

        // Assert
        Assert.Contains("Conflicting workload registration",
            Assert.IsType<InvalidOperationException>(error).Message, StringComparison.Ordinal);
    }

    /// <summary>A typed projector whose store name was never registered fails at host start, naming it.</summary>
    [Fact]
    public async Task ShouldRejectStartupGivenTypedProjectorWithoutStoreRegistration()
    {
        // Arrange
        var builder = Host.CreateApplicationBuilder();
        _ = builder.Services.AddPortia()
            .AddProjectionStore<IProjectionStore, InMemoryProjectionStore>("balance")
            .AddProjector<RepeatedProjector>("balances", EventStreamPattern.ForPattern("test", "repeated"));
        using var host = builder.Build();

        // Act
        var error = await Record.ExceptionAsync(() => host.StartAsync(TestContext.Current.CancellationToken));

        // Assert
        var failure = Assert.IsType<InvalidOperationException>(error);
        Assert.Contains("'balances'", failure.Message, StringComparison.Ordinal);
        Assert.Contains("AddProjectionStore", failure.Message, StringComparison.Ordinal);
    }

    /// <summary>A projector type the application also registered itself fails at host start instead of being replaced.</summary>
    [Fact]
    public async Task ShouldRejectStartupGivenProjectorRegisteredOutsideAddProjector()
    {
        // Arrange
        var builder = Host.CreateApplicationBuilder();
        _ = builder.Services.AddScoped(_ => new RepeatedProjector(new InMemoryProjectionStore()));
        _ = builder.Services.AddPortia()
            .AddProjectionStore<IProjectionStore, InMemoryProjectionStore>("repeated")
            .AddProjector<RepeatedProjector>("repeated", EventStreamPattern.ForPattern("test", "repeated"));
        using var host = builder.Build();

        // Act
        var error = await Record.ExceptionAsync(() => host.StartAsync(TestContext.Current.CancellationToken));

        // Assert
        var failure = Assert.IsType<InvalidOperationException>(error);
        Assert.Contains(nameof(RepeatedProjector), failure.Message, StringComparison.Ordinal);
        Assert.Contains("AddProjector", failure.Message, StringComparison.Ordinal);
    }

    /// <summary>A projector with no constructor parameter for its store fails at host start, naming the port.</summary>
    [Fact]
    public async Task ShouldRejectStartupGivenProjectorWithoutStoreParameter()
    {
        // Arrange
        var builder = Host.CreateApplicationBuilder();
        _ = builder.Services.AddPortia()
            .AddProjectionStore<IStorelessProjection, StorelessProjectionStore>("storeless")
            .AddProjector<StorelessProjector>("storeless", EventStreamPattern.ForPattern("test", "repeated"));
        using var host = builder.Build();

        // Act
        var error = await Record.ExceptionAsync(() => host.StartAsync(TestContext.Current.CancellationToken));

        // Assert
        var failure = Assert.IsType<InvalidOperationException>(error);
        Assert.Contains("'storeless'", failure.Message, StringComparison.Ordinal);
        Assert.Contains(nameof(IStorelessProjection), failure.Message, StringComparison.Ordinal);
    }

    /// <summary>Activating a projector that cannot take its store names the port, even outside a started host.</summary>
    [Fact]
    public async Task ShouldNamePortGivenScenarioProjectorWithoutStoreParameter()
    {
        // Arrange
        var scenario = new ProjectorScenario().Given(new RepeatedEvent());

        // Act
        var error = await Record.ExceptionAsync(() => scenario.RunAsync<StorelessProjector>(builder =>
            builder.AddProjectionStore<IStorelessProjection, StorelessProjectionStore>("storeless")
                .AddProjector<StorelessProjector>("storeless", EventStreamPattern.ForPattern("test", "repeated")),
            TestContext.Current.CancellationToken));

        // Assert
        var failure = Assert.IsType<InvalidOperationException>(error);
        Assert.Contains("'storeless'", failure.Message, StringComparison.Ordinal);
        Assert.Contains(nameof(IStorelessProjection), failure.Message, StringComparison.Ordinal);
    }

    interface IStorelessProjection;

    sealed class StorelessProjectionStore : InMemoryProjectionStore, IStorelessProjection;

    /// <summary>The named store receives writes and commits progress even when it implements another dependency.</summary>
    [Fact]
    public async Task ShouldBindNamedStoreToDeclaredPortGivenAnotherMatchingDependency()
    {
        // Arrange
        const string name = "balance";
        var source = EventStreamPattern.ForPattern("test", "balances");
        var store = new BalanceProjectionStore();
        var otherBalance = new SeparateBalance();
        var opening = new OpeningBalance();
        var scenario = new ProjectorScenario().Given(new RepeatedEvent());
        var ct = TestContext.Current.CancellationToken;

        // Act
        await scenario.RunAsync<BalanceProjector>(builder =>
        {
            _ = builder.Services.AddSingleton<IOpeningBalance>(opening);
            _ = builder.Services.AddSingleton(store);
            _ = builder.AddProjectionStore<IBalanceProjection, BalanceProjectionStore>(name)
                .AddProjector<BalanceProjector>(name, source);
            _ = builder.Services.AddSingleton<IBalanceProjection>(otherBalance);
        }, ct);

        // Assert
        Assert.Equal(12, store.Balance);
        Assert.Equal(0, otherBalance.Balance);
        Assert.NotEqual(ProjectionCheckpoint.Start,
            await store.LoadCheckpointAsync(new CheckpointIdentity(name, source), ct));
    }

    /// <summary>
    ///     Two projection stores cannot share one application port: plain injection of the port would
    ///     silently resolve whichever store registered last.
    /// </summary>
    [Fact]
    public void ShouldRejectRegistrationGivenTwoStoresClaimingOnePort()
    {
        // Arrange
        var builder = new ServiceCollection().AddPortia();
        _ = builder.AddProjectionStore<IProjectionStore, InMemoryProjectionStore>("balances-v1");

        // Act
        var error = Record.Exception(() =>
            builder.AddProjectionStore<IProjectionStore, AlternativeProjectionStore>("balances-v2"));

        // Assert
        var failure = Assert.IsType<InvalidOperationException>(error);
        Assert.Contains("'balances-v1'", failure.Message, StringComparison.Ordinal);
        Assert.Contains(nameof(IProjectionStore), failure.Message, StringComparison.Ordinal);
    }

    sealed class AlternativeProjectionStore : InMemoryProjectionStore;

    static RequestTransportRegistration Transport(
        string operation = "execute",
        string discriminator = "transport-conflict"
    ) => new(typeof(TransportConflictRequest),
        [RequestTransportId.Callable],
        new RequestRouteAttribute("tests", "requests", "universal", operation),
        new DiscriminatorAttribute(discriminator));
}

sealed record TransportConflictRequest : IRequest;

/// <summary>An event selected by the repeated typed projector.</summary>
[Discriminator("test.repeated")]
public sealed record RepeatedEvent : DomainEvent;

// A typed projector registered more than once by the same composition.
sealed class RepeatedProjector(IProjectionStore store) : IProjectorHandler<RepeatedEvent>
{
    public IProjectionStore Store { get; } = store;

    public ValueTask<Result> HandleAsync(IProjectorContext<RepeatedEvent> context, CancellationToken ct) =>
        ValueTask.FromResult(Result.Success);
}

interface IBalanceProjection
{
    void Record(int balance);
}

interface IOpeningBalance
{
    int Opening { get; }
}

sealed class OpeningBalance : IOpeningBalance
{
    public int Opening => 12;
}

sealed class SeparateBalance : IBalanceProjection
{
    public int Balance { get; private set; }

    public void Record(int balance) => Balance = balance;
}

sealed class BalanceProjectionStore : InMemoryProjectionStore, IOpeningBalance, IBalanceProjection
{
    public int Balance { get; private set; }
    public int Opening => -1;

    public void Record(int balance)
    {
        var previous = Balance;
        StageWrite(() => Balance = balance, () => Balance = previous);
    }
}

sealed class BalanceProjector(IOpeningBalance opening, IBalanceProjection balance) : IProjectorHandler<RepeatedEvent>
{
    public ValueTask<Result> HandleAsync(IProjectorContext<RepeatedEvent> context, CancellationToken ct)
    {
        balance.Record(opening.Opening);
        return ValueTask.FromResult(Result.Success);
    }
}

// A projector that cannot be constructed, used only to be refused.
abstract class AbstractProjector(IProjectionStore target) : IProjectorHandler<RepeatedEvent>
{
    public static EventStreamPattern Source { get; } = EventStreamPattern.ForPattern("test", "abstract");

    public IProjectionStore Target { get; } = target;

    public ValueTask<Result> HandleAsync(IProjectorContext<RepeatedEvent> context, CancellationToken ct) =>
        ValueTask.FromResult(Result.Success);
}

// A second handler for the same request, used only to collide with the first.
sealed class SecondUniversalActionHandler : IRequestHandler<UniversalAction>
{
    public ValueTask<Result> HandleAsync(IRequestContext<UniversalAction> context, CancellationToken ct) =>
        ValueTask.FromResult(Result.Success);
}

// An authorizer used only to exercise stage conflicts.
sealed class UniversalActionAuthorizer : IRequestAuthorizer<UniversalAction>
{
    public ValueTask<Result> AuthorizeAsync(IRequestContext<UniversalAction> context, CancellationToken ct) =>
        ValueTask.FromResult(Result.Success);
}

// A behavior used only to exercise order conflicts.
sealed class CountingBehavior : IRequestPipelineBehavior<UniversalAction>
{
    public ValueTask<Result> HandleAsync(
        IRequestContext<UniversalAction> context,
        RequestPipelineNext next,
        CancellationToken ct
    ) => next(ct);
}

// A component that wrongly claims both the authorizer and the guard role.
sealed class DualRoleComponent : IRequestAuthorizer<UniversalAction>, IRequestGuard<UniversalAction>
{
    public ValueTask<Result> AuthorizeAsync(IRequestContext<UniversalAction> context, CancellationToken ct) =>
        ValueTask.FromResult(Result.Success);

    public ValueTask<Result> GuardAsync(IRequestContext<UniversalAction> context, CancellationToken ct) =>
        ValueTask.FromResult(Result.Success);
}

// A typed projector that never asks for its projection store, used only to be refused.
sealed class StorelessProjector : IProjectorHandler<RepeatedEvent>
{
    public ValueTask<Result> HandleAsync(IProjectorContext<RepeatedEvent> context, CancellationToken ct) =>
        ValueTask.FromResult(Result.Success);
}
