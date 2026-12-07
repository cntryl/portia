using Cntryl.Cassie.Connection;
using Microsoft.Extensions.Hosting;

namespace Cntryl.Portia;

/// <summary>Checks that Cassie repository misuse fails permanently and that registration mismatches fail at startup.</summary>
public sealed partial class CassieProjectionMisuseTests
{
    const string UnreachableServer = "Host=127.0.0.1;Port=1;Database=postgres;Username=root;Password=unused";
    static readonly CheckpointIdentity Identity = new("Probe", EventStreamPattern.ForPattern("misuse", "accounts"));

    /// <summary>A typed Cassie projector must declare the application schema it initializes.</summary>
    [Fact]
    public async Task ShouldRejectMissingTypedCassieSchemaGivenProjectorComposition()
    {
        // Arrange
        var services = new ServiceCollection();
        _ = services.AddSingleton<IDomainEventReader>(new InMemoryEventStore());
        _ = services.AddScoped(sp =>
            new ProbeRepository(sp.GetRequiredService<CassieProjectionDatabase>(), "Probe"));
        _ = services.AddPortia().AddCassie(UnreachableServer)
            .AddProjector<TypedProbeProjector, ProbeRepository>(
                "Probe",
                EventStreamPattern.ForPattern("misuse", "accounts"),
                configure: null)
            .AddCassieSchema("Probe", static (_, _) => ValueTask.CompletedTask)
            .AddWorkers().UseSingleProcessWorkloads();
        await using var provider = services.BuildServiceProvider();

        // Act
        var failure = await Record.ExceptionAsync(() =>
            provider.InitializeCassieSchemasAsync(TestContext.Current.CancellationToken).AsTask());

        // Assert
        var error = Assert.IsType<InvalidOperationException>(failure);
        Assert.Contains("Probe", error.Message, StringComparison.Ordinal);
        Assert.Contains("schema", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Both typed registrations inject the same scoped repository used by projection processing.</summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task ShouldResolveScopedRepositoryGivenTypedCassieRegistration(bool versioned, bool useFactory)
    {
        // Arrange
        var services = new ServiceCollection();
        _ = services.AddSingleton<IDomainEventReader>(new InMemoryEventStore());
        var builder = services.AddPortia().AddCassie(UnreachableServer);
        var repositoryType = versioned ? typeof(DeclaredRepository) : typeof(UnversionedRepository);
        var factoryCalls = 0;

        if (useFactory)
        {
            _ = services.AddScoped(repositoryType, sp =>
            {
                factoryCalls++;
                var database = sp.GetRequiredService<CassieProjectionDatabase>();
                return versioned ? new DeclaredRepository(database) : new UnversionedRepository(database);
            });
        }

        if (versioned)
        {
            _ = builder.AddProjector<TypedProbeProjector, DeclaredRepository>(
                DeclaredRepository.ProjectionVersion.ComponentName,
                Identity.Pattern,
                configure: options => options.Processing = new ProjectionRunOptions
                {
                    Version = DeclaredRepository.ProjectionVersion.Version
                });
        }
        else
        {
            _ = builder.AddCassieSchema("unversioned", static (_, _) => ValueTask.CompletedTask)
                .AddCassieSchema("unversioned", static (_, _) => ValueTask.CompletedTask)
                .AddProjector<TypedProbeProjector, UnversionedRepository>(
                    "unversioned",
                    Identity.Pattern);
        }

        await using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true });
        await using var firstScope = provider.CreateAsyncScope();
        await using var secondScope = provider.CreateAsyncScope();
        var registration = provider.GetRequiredService<ProjectorRegistration>();

        // Act
        var first = registration.Resolve(firstScope.ServiceProvider);
        var second = registration.Resolve(secondScope.ServiceProvider);

        // Assert
        Assert.Same(firstScope.ServiceProvider.GetRequiredService(repositoryType), first.Store);
        Assert.Same(secondScope.ServiceProvider.GetRequiredService(repositoryType), second.Store);
        Assert.NotSame(first.Store, second.Store);
        Assert.Equal(useFactory ? 2 : 0, factoryCalls);
    }

    /// <summary>A store key can select a named Cassie repository through its base type.</summary>
    [Fact]
    public async Task ShouldResolveNamedRepositoryGivenTypedCassieRegistration()
    {
        // Arrange
        var services = new ServiceCollection();
        _ = services.AddSingleton<IDomainEventReader>(new InMemoryEventStore());
        _ = services.AddKeyedScoped<CassieProjectionRepository>("named", static (sp, _) =>
            new ProbeRepository(sp.GetRequiredService<CassieProjectionDatabase>(), "Probe"));
        _ = services.AddPortia().AddCassie(UnreachableServer)
            .AddCassieSchema("Probe", static (_, _) => ValueTask.CompletedTask)
            .AddProjector<TypedProbeProjector, CassieProjectionRepository>(
                "Probe",
                Identity.Pattern,
                storeKey: "named");

        // Act
        await using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true });
        await using var scope = provider.CreateAsyncScope();
        var projector = scope.ServiceProvider.GetRequiredService<ProjectorRegistration>().Resolve(scope.ServiceProvider);

        // Assert
        Assert.Same(scope.ServiceProvider.GetRequiredKeyedService<CassieProjectionRepository>("named"), projector.Store);
        Assert.DoesNotContain(services, descriptor =>
            descriptor.ServiceType == typeof(CassieProjectionRepository) && !descriptor.IsKeyedService);
    }

    /// <summary>Reading through the query path inside an open batch is a defect a retry cannot fix.</summary>
    [Fact]
    public async Task ShouldClassifyMisuseAsPermanentGivenQueryReadDuringBatch()
    {
        // Arrange
        var activity = new CassieProjectionActivityGate();

        // Act
        await activity.EnterBatchAsync(TestContext.Current.CancellationToken);

        // Assert
        var misuse = Assert.Throws<NotSupportedException>(() => activity.EnterRead());

        Assert.False(Diagnose(misuse).IsTransient);
    }

    /// <summary>A second batch on the same repository instance is a defect a retry cannot fix.</summary>
    [Fact]
    public async Task ShouldClassifyMisuseAsPermanentGivenOverlappingBatches()
    {
        // Arrange
        var activity = new CassieProjectionActivityGate();

        // Act
        await activity.EnterBatchAsync(TestContext.Current.CancellationToken);

        // Assert
        var misuse = await Assert.ThrowsAsync<NotSupportedException>(() => activity.EnterBatchAsync(TestContext.Current.CancellationToken).AsTask());

        Assert.False(Diagnose(misuse).IsTransient);
    }

    /// <summary>Writing outside a projection batch is a defect a retry cannot fix.</summary>
    [Fact]
    public async Task ShouldClassifyMisuseAsPermanentGivenWriteOutsideBatch()
    {
        // Arrange
        await using var source = new CassieDataSource(UnreachableServer);
        using var database = new CassieProjectionDatabase(source);

        // Act
        await using var repository = new ProbeRepository(database, "Probe");

        // Assert
        var misuse = Assert.Throws<NotSupportedException>(() => repository.Write());

        Assert.False(Diagnose(misuse).IsTransient);
    }

    /// <summary>A repository constructed for another projector stops the host before any batch runs.</summary>
    [Fact]
    public async Task ShouldRejectStartupGivenRepositoryNamedForAnotherProjector()
    {
        // Arrange
        var services = new ServiceCollection();
        _ = services.AddSingleton<IDomainEventReader>(new InMemoryEventStore());
        _ = services.AddScoped(sp =>
            new ProbeRepository(sp.GetRequiredService<CassieProjectionDatabase>(), "SomethingElse"));
        _ = services.AddPortia().AddCassie(UnreachableServer)
            .AddCassieSchema("Probe", static (_, _) => ValueTask.CompletedTask)
            .AddProjector<ProbeProjector>("Probe", WorkloadScope.Global)
            .AddWorkers().UseSingleProcessWorkloads();

        // Act
        await using var provider = services.BuildServiceProvider();

        // Assert
        var worker = Assert.IsAssignableFrom<IHostedLifecycleService>(
            Assert.Single(provider.GetServices<IHostedService>().OfType<BackgroundService>()));

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => worker.StartingAsync(TestContext.Current.CancellationToken));

        Assert.Contains("SomethingElse", error.Message, StringComparison.Ordinal);
        Assert.Contains("'Probe'", error.Message, StringComparison.Ordinal);
    }

    /// <summary>A registered version needs the same version declared by the native repository.</summary>
    [Fact]
    public async Task ShouldRejectStartupGivenRepositoryVersionMismatch()
    {
        // Arrange
        var services = new ServiceCollection();
        _ = services.AddSingleton<IDomainEventReader>(new InMemoryEventStore());
        _ = services.AddScoped(sp =>
            new ProbeRepository(sp.GetRequiredService<CassieProjectionDatabase>(), "Probe"));
        _ = services.AddPortia().AddCassie(UnreachableServer)
            .AddCassieSchema("Probe", static (_, _) => ValueTask.CompletedTask)
            .AddProjector<ProbeProjector>("Probe", WorkloadScope.Global,
                options => options.Processing = new ProjectionRunOptions { Version = 1 })
            .AddWorkers().UseSingleProcessWorkloads();
        await using var provider = services.BuildServiceProvider();
        var worker = Assert.IsAssignableFrom<IHostedLifecycleService>(
            Assert.Single(provider.GetServices<IHostedService>().OfType<BackgroundService>()));

        // Act
        var error = await Record.ExceptionAsync(() => worker.StartingAsync(TestContext.Current.CancellationToken));

        // Assert
        var failure = Assert.IsType<InvalidOperationException>(error);
        Assert.Contains("'Probe'", failure.Message, StringComparison.Ordinal);
        Assert.Contains("version", failure.Message, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>The repository declaration supplies the registration name and version without a startup schema.</summary>
    [Fact]
    public async Task ShouldUseDeclaredVersionGivenVersionedCassieRegistration()
    {
        // Arrange
        var services = new ServiceCollection();
        _ = services.AddSingleton<IDomainEventReader>(new InMemoryEventStore());
        _ = services.AddScoped<DeclaredRepository>();
        _ = services.AddPortia().AddCassie(UnreachableServer)
            .AddProjector<DeclaredProjector>(
                DeclaredRepository.ProjectionVersion.ComponentName,
                WorkloadScope.Global,
                options => options.Processing = new ProjectionRunOptions
                {
                    Version = DeclaredRepository.ProjectionVersion.Version,
                    MaxEventsPerPass = 7
                })
            .AddWorkers().UseSingleProcessWorkloads();
        await using var provider = services.BuildServiceProvider();
        var worker = Assert.IsAssignableFrom<IHostedLifecycleService>(
            Assert.Single(provider.GetServices<IHostedService>().OfType<BackgroundService>()));

        // Act
        await worker.StartingAsync(TestContext.Current.CancellationToken);

        // Assert
        var registration = Assert.Single(provider.GetServices<WorkloadRegistration>());
        Assert.Equal("declared", registration.Name);
        Assert.Equal(2L, registration.Processing.Version);
        Assert.Equal(7, registration.Processing.MaxEventsPerPass);
    }

    /// <summary>Rejects competing authentication settings before any services are registered.</summary>
    [Fact]
    public void ShouldRejectFixedPasswordGivenProviderWhenRegisteringCassie()
    {
        // Arrange
        var services = new ServiceCollection();
        var builder = services.AddPortia();

        // Act
        var failure = Record.Exception(() => builder.AddCassie(new CassiePasswordProviderOptions
        {
            ConnectionString = UnreachableServer,
            PasswordProvider = static (_, _) => ValueTask.FromResult("unused-token")
        }));

        // Assert
        var error = Assert.IsType<ArgumentException>(failure);
        Assert.Equal("connectionString", error.ParamName);
        Assert.DoesNotContain(services, descriptor => descriptor.ServiceType == typeof(CassieDataSource));
    }

    /// <summary>Uses the host service provider to obtain the callback on physical opens.</summary>
    [Fact]
    public async Task ShouldResolveProviderFromHostGivenPasswordlessRegistrationWhenConnectionOpens()
    {
        // Arrange
        const string passwordless = "Host=127.0.0.1;Port=1;Database=postgres;Username=cassie_aws_iam";
        var services = new ServiceCollection();
        var probe = new PasswordProviderProbe();
        _ = services.AddSingleton(probe);
        _ = services.AddPortia().AddCassie(new CassiePasswordProviderOptions
        {
            ConnectionString = passwordless,
            PasswordProvider = static (host, token) => host.GetRequiredService<PasswordProviderProbe>().GetPassword(token)
        });
        await using var host = services.BuildServiceProvider();
        var source = host.GetRequiredService<CassieDataSource>();
        await using var connection = source.CreateConnection();

        // Act
        var failure = await Record.ExceptionAsync(() => connection.OpenAsync(TestContext.Current.CancellationToken));

        // Assert
        _ = Assert.IsType<InvalidOperationException>(failure);
        Assert.Equal(1, probe.Calls);
        Assert.Equal(passwordless, source.ConnectionString);
    }

    sealed class PasswordProviderProbe
    {
        public int Calls { get; private set; }

        public ValueTask<string> GetPassword(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Calls++;
            return ValueTask.FromException<string>(new InvalidOperationException("Test provider failure."));
        }
    }

    static ProcessorFailureException Diagnose(Exception thrown) =>
        new(Identity, ProjectionCheckpoint.Start, ProcessorFailureStage.Handling, innerException: thrown);

    internal sealed class ProbeRepository(CassieProjectionDatabase database, string componentName)
        : CassieProjectionRepository(database, componentName)
    {
        public void Write() => CreateCommand("SELECT 1").Dispose();
    }

    internal sealed partial class ProbeProjector(ProbeRepository repository)
        : BatchProjector(repository, EventStreamPattern.ForPattern("misuse", "accounts"), "Probe"),
            IProjectorHandler<ValueChanged>
    {
        public ValueTask<Result> HandleAsync(IProjectorContext<ValueChanged> context, CancellationToken ct) =>
            ValueTask.FromResult(Result.Success);
    }

    internal sealed class DeclaredRepository(CassieProjectionDatabase database)
        : CassieProjectionRepository(database, ProjectionVersion, ["declared"], static (_, _) => ValueTask.CompletedTask),
            ICassieVersionedProjectionRepository
    {
        public static CassieProjectionVersion ProjectionVersion { get; } = new("declared", 2);
    }

    internal sealed class UnversionedRepository(CassieProjectionDatabase database)
        : CassieProjectionRepository(database, "unversioned");

    internal sealed partial class DeclaredProjector(DeclaredRepository repository)
        : BatchProjector(repository, EventStreamPattern.ForPattern("misuse", "accounts"),
            DeclaredRepository.ProjectionVersion.ComponentName), IProjectorHandler<ValueChanged>
    {
        public ValueTask<Result> HandleAsync(IProjectorContext<ValueChanged> context, CancellationToken ct) =>
            ValueTask.FromResult(Result.Success);
    }

    internal sealed class TypedProbeProjector(CassieProjectionRepository repository)
        : IProjectorHandler<ValueChanged>
    {
        public CassieProjectionRepository Repository { get; } = repository;

        public ValueTask<Result> HandleAsync(IProjectorContext<ValueChanged> context, CancellationToken ct) =>
            ValueTask.FromResult(Result.Success);
    }
}
