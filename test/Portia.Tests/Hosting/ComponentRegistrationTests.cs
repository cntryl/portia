namespace Cntryl.Portia;

/// <summary>
///     Verifies that reactors and projectors declared in the compilation are registered into a
///     service collection through explicit component declarations and typed descriptors.
/// </summary>
public sealed class ComponentRegistrationTests
{
    /// <summary>
    ///     Verifies that the request bus is resolvable after explicit registration, so a consumer
    ///     never has to remember to register it manually.
    /// </summary>
    [Fact]
    public void ShouldResolveRequestBusGivenExplicitRegistration()
    {
        // Arrange
        var services = new ServiceCollection();
        // A permission-guarded request exists somewhere in this compilation (see
        // RequestAuthorizationTests), so the generated bus needs an IPermissionEvaluator too —
        // not registered by AddPortia itself, same as any other app-provided
        // dependency (IEventStore, IRequestSerializer, ...).
        _ = services.AddSingleton<IPermissionEvaluator>(TestPermissionEvaluator.AllowAll());
        _ = services.AddFrameworkTests();
        using var provider = services.BuildServiceProvider();

        // Act
        var bus = provider.GetRequiredService<IRequestBus>();

        // Assert
        Assert.NotNull(bus);
    }

    /// <summary>A component the generator did not see is refused when it is registered, not when it first runs.</summary>
    /// <param name="reactor">Whether to register a reactor instead of a projector.</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ShouldRejectRegistrationGivenComponentWithoutGeneratedDispatch(bool reactor)
    {
        // Arrange
        var portia = new ServiceCollection().AddPortia();
        var source = EventStreamPattern.ForPattern("test", "undispatched");

        // Act
        var error = Record.Exception(() => reactor
            ? portia.AddReactor<Undispatched>("undispatched", source)
            : portia.AddProjector<Undispatched, ITestProjectionRepository>(new CheckpointIdentity("undispatched", source)));

        // Assert
        Assert.StartsWith("Missing generated dispatch", Assert.IsType<InvalidOperationException>(error).Message,
            StringComparison.Ordinal);
    }

    internal sealed class Undispatched : IProjector, IReactor;

    /// <summary>
    ///     Verifies that a concrete reactor is resolvable after explicit registration.
    /// </summary>
    [Fact]
    public void ShouldResolveReactorGivenExplicitRegistration()
    {
        // Arrange
        var services = new ServiceCollection();
        _ = services.AddSingleton(new RecordingAggregateRepository());
        _ = services.AddFrameworkTests();
        _ = services.AddPortia().AddReactor<TestReactor>(TestReactor.Name, TestReactor.Source);
        using var provider = services.BuildServiceProvider();

        // Act
        var reactor = provider.GetRequiredService<TestReactor>();

        // Assert
        Assert.NotNull(reactor);
    }

    /// <summary>
    ///     Verifies that a concrete projector is resolvable after explicit registration.
    /// </summary>
    [Fact]
    public void ShouldResolveProjectorGivenExplicitRegistration()
    {
        // Arrange
        var services = new ServiceCollection();
        _ = services.AddScoped<ITestProjectionRepository>(_ => new UnusedProjectionTarget());
        _ = services.AddFrameworkTests();
        _ = services.AddPortia().AddTestProjector<TestProjector>("test-projector", TestProjector.Source);
        using var provider = services.BuildServiceProvider();

        // Act
        var projector = provider.GetRequiredService<TestProjector>();

        // Assert
        Assert.NotNull(projector);
    }

    /// <summary>
    ///     Container validation reports a reactor's missing constructor dependencies, and the builder reports a
    ///     typed projector whose projection store was never registered under its name.
    /// </summary>
    [Fact]
    public void ShouldIdentifyComponentsGivenMissingWorkloadDependencies()
    {
        // Arrange
        var services = new ServiceCollection();
        var builder = services.AddPortia()
            .AddProjector<TestProjector, ITestProjectionRepository>(new CheckpointIdentity("projector", TestProjector.Source))
            .AddReactor<TestReactor>("reactor", TestReactor.Source);
        var options = new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true };

        // Act
        var exception = Record.Exception(() => services.BuildServiceProvider(options));
        var binding = Record.Exception(builder.ValidateProjectorComposition);

        // Assert
        var failure = Assert.IsType<AggregateException>(exception);
        var errors = failure.Flatten().InnerExceptions;
        Assert.Contains(errors, error =>
            error.Message.Contains(nameof(TestReactor), StringComparison.Ordinal) &&
            error.Message.Contains(nameof(RecordingAggregateRepository), StringComparison.Ordinal));
        Assert.Contains(nameof(ITestProjectionRepository), Assert.IsType<InvalidOperationException>(binding).Message, StringComparison.Ordinal);
    }

    /// <summary>A projector whose workload options are invalid is refused before it is registered.</summary>
    [Fact]
    public void ShouldRejectProjectorGivenZeroPollInterval()
    {
        // Arrange
        var services = new ServiceCollection();
        var builder = services.AddPortia();

        // Act
        var error = Record.Exception(() => builder.AddTestProjector<TestProjector>("rejected", TestProjector.Source,
            options => options.PollInterval = TimeSpan.Zero));

        // Assert
        _ = Assert.IsType<ArgumentOutOfRangeException>(error);
        Assert.DoesNotContain(services, item => item.ServiceType == typeof(WorkloadRegistration));
    }

    /// <summary>A failed configuration leaves the projector registration available for a valid definition.</summary>
    [Fact]
    public void ShouldAcceptCorrectedProjectorGivenRejectedRegistration()
    {
        // Arrange
        var services = new ServiceCollection();
        var builder = services.AddPortia();
        _ = Record.Exception(() => builder.AddTestProjector<TestProjector>("rejected", TestProjector.Source,
            options => options.PollInterval = TimeSpan.Zero));

        // Act
        var error = Record.Exception(() => builder.AddTestProjector<TestProjector>("accepted", TestProjector.Source));

        // Assert
        Assert.Null(error);
        using var provider = services.BuildServiceProvider();
        Assert.Equal("accepted", Assert.Single(provider.GetServices<WorkloadRegistration>()).Name);
    }

    /// <summary>
    ///     Verifies that the reactor registry lets a runner enumerate and resolve every reactor
    ///     declared in this compilation without knowing its concrete type up front.
    /// </summary>
    [Fact]
    public void ShouldResolveReactorGivenReactorRegistration()
    {
        // Arrange
        var services = new ServiceCollection();
        _ = services.AddSingleton(new RecordingAggregateRepository());
        _ = services.AddSingleton<IProjectionCheckpointStore>(new InMemoryProjectionCheckpointStore());
        _ = services.AddFrameworkTests();
        _ = services.AddPortia().AddReactor<TestReactor>(TestReactor.Name, TestReactor.Source);

        // Act
        using var provider = services.BuildServiceProvider();

        // Assert
        var registration = Assert.Single(provider.GetServices<ReactorRegistration>(),
            r => r.ReactorType == typeof(TestReactor));
        var reactor = registration.Resolve(provider);

        _ = Assert.IsType<DispatchedReactor<TestReactor>>(reactor);
    }

    /// <summary>
    ///     Verifies that the projector registry lets a runner enumerate and run every projector
    ///     declared in this compilation without knowing its concrete or projection type up front.
    /// </summary>
    [Fact]
    public async Task ShouldRunProjectorGivenProjectorRegistration()
    {
        // Arrange
        var id = Uuid.CreateVersion4();
        var stream = new EventStreamAddress("test", "projectors", id.ToString());
        var store = new InMemoryEventStore();
        var ev = new ValueChanged(42);
        ev.AttachMetadata(new DomainEventMetadata(Uuid.CreateVersion4(), id, 1, DateTimeOffset.UtcNow));
        await store.AppendAsync(stream, 0, [ev], TestContext.Current.CancellationToken);
        var target = new RecordingProjectionTarget();
        var services = new ServiceCollection();
        _ = services.AddScoped<ITestProjectionRepository>(_ => target);
        _ = services.AddFrameworkTests();
        _ = services.AddPortia().AddTestProjector<TestProjector>("test-projector", TestProjector.Source);
        using var provider = services.BuildServiceProvider();

        // Act
        var runner = new ProjectorRunner(store);

        // Assert
        var registration = Assert.Single(provider.GetServices<ProjectorRegistration>(),
            r => r.ProjectorType == typeof(TestProjector));
        _ = await runner.RunAsync(registration.Resolve(provider), ProjectionCheckpoint.Start, ct: TestContext.Current.CancellationToken);

        Assert.Equal(42, target.Projection.Value);
    }

    /// <summary>
    ///     Verifies that every routed, transport-marked request declared in this compilation is
    ///     registered with the transports it actually implements, and only those.
    /// </summary>
    [Fact]
    public void ShouldRegisterTransportIdsGivenDeclaredMarkers()
    {
        // Arrange
        var services = new ServiceCollection();
        _ = services.AddSingleton(new RecordingAggregateRepository());
        _ = services.AddScoped<ITestProjectionRepository>(_ => new UnusedProjectionTarget());
        _ = services.AddFrameworkTests();
        using var provider = services.BuildServiceProvider();

        // Act
        var registrations = provider.GetServices<RequestTransportRegistration>().ToList();

        // Assert
        var createUser = Assert.Single(registrations, r => r.RequestType == typeof(CreateUser));
        Assert.True(createUser.Transports.SetEquals([RequestTransportId.Callable]));
        Assert.Equal("*", createUser.Route.Realm);
        Assert.Equal("identity", createUser.Route.Area);
        Assert.Equal("users", createUser.Route.Resource);
        Assert.Equal("create", createUser.Route.Operation);

        var sendWelcomeEmail = Assert.Single(registrations, r => r.RequestType == typeof(SendWelcomeEmail));
        Assert.True(sendWelcomeEmail.Transports.SetEquals(
        [
            RequestTransportId.Callable, RequestTransportId.Queue, RequestTransportId.Notice,
            RequestTransportId.Schedule
        ]));
        Assert.Equal("welcome", sendWelcomeEmail.Route.Operation);

        var custom = Assert.Single(registrations, r => r.RequestType == typeof(CustomTransportRequest));
        Assert.True(custom.Transports.SetEquals([new RequestTransportId("custom-adapter")]));
    }

    /// <summary>Verifies transport IDs remain safe, stable tokens.</summary>
    [Theory]
    [InlineData("")]
    [InlineData("queue/priority")]
    [InlineData("notice ")]
    public void ShouldRejectTransportIdGivenInvalidValue(string value) =>
        _ = Assert.Throws<ArgumentException>(() => new RequestTransportId(value));

    /// <summary>Verifies an uninitialized transport ID still formats as a string, as its signature promises.</summary>
    [Fact]
    public void ShouldFormatAsEmptyGivenDefaultTransportId() =>
        Assert.Equal(string.Empty, default(RequestTransportId).ToString());

    /// <summary>Verifies registrations cannot contain the invalid default transport ID.</summary>
    [Fact]
    public void ShouldRejectRegistrationGivenDefaultTransportId()
    {
        // Arrange
        var route = new RequestRouteAttribute("test", "requests", "probe", "run");

        // Act
        var discriminator = new DiscriminatorAttribute("test.request.probe");

        // Assert
        _ = Assert.Throws<ArgumentException>(() => new RequestTransportRegistration(
            typeof(CreateUser), [default], route, discriminator));
    }
}
