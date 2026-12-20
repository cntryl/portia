// These fixtures deliberately bind a concrete projection store to exercise the store contract itself.
#pragma warning disable PORTIA112

using Cntryl.Cassie.Connection;
using Microsoft.Extensions.Hosting;

namespace Cntryl.Portia;

/// <summary>Checks that Cassie repository misuse fails permanently and that registration mismatches fail at startup.</summary>
public sealed partial class CassieProjectionMisuseTests
{
    const string UnreachableServer = "Host=127.0.0.1;Port=1;Database=postgres;Username=root;Password=unused";
    static readonly CheckpointIdentity Identity = new("Probe", EventStreamPattern.ForPattern("misuse", "accounts"));

    /// <summary>Cassie versioned stores require the projector to select the in-place strategy explicitly.</summary>
    [Fact]
    public async Task ShouldRejectSideBySideDeclarationGivenInPlaceStore()
    {
        // Arrange
        var services = new ServiceCollection();
        _ = services.AddPortia().AddCassie(UnreachableServer);
        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<CassieProjectionDatabase>();
        var declaration = new ProjectorIdentity(Identity).ForVersion(1, ProjectionRebuildStrategy.SideBySide);

        // Act
        var error = Record.Exception(() => new StrategyProbeRepository(database, declaration));

        // Assert
        Assert.Contains("in-place", Assert.IsType<ArgumentException>(error).Message, StringComparison.Ordinal);
    }

    sealed class StrategyProbeRepository(CassieProjectionDatabase database, ProjectorIdentity declaration)
        : CassieProjectionStore(database, declaration, ["probe"], static (_, _) => ValueTask.CompletedTask);

    /// <summary>A typed Cassie projector must declare the application schema it initializes.</summary>
    [Fact]
    public async Task ShouldRejectMissingTypedCassieSchemaGivenProjectorComposition()
    {
        // Arrange
        var services = new ServiceCollection();
        _ = services.AddSingleton<IDomainEventReader>(new InMemoryEventStore());
        _ = services.AddScoped<CassieProjectionStore>(sp =>
            new ProbeRepository(sp.GetRequiredService<CassieProjectionDatabase>(), "Probe"));
        _ = services.AddPortia().AddCassie(UnreachableServer)
            .RequireCassieSchema("Probe")
            .AddTestProjector<TypedProbeProjector, CassieProjectionStore>(new ProjectorIdentity(Identity))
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

    /// <summary>Ordinary scoped DI supplies the adapter used for data and progress.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ShouldResolveScopedRepositoryGivenCassieWritePort(bool versioned)
    {
        // Arrange
        var services = new ServiceCollection();
        _ = services.AddSingleton<IDomainEventReader>(new InMemoryEventStore());
        var identity = versioned ? DeclaredIdentity : Identity;
        var builder = services.AddPortia().AddCassie(UnreachableServer)
            .AddTestProjector<TypedProbeProjector, CassieProjectionStore>(new ProjectorIdentity(identity));
        _ = services.AddScoped<CassieProjectionStore>(scope =>
        {
            var database = scope.GetRequiredService<CassieProjectionDatabase>();
            return versioned ? new DeclaredRepository(database, identity) : new ProbeRepository(database, "Probe");
        });
        builder.ValidateProjectorComposition();
        await using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true });
        await using var firstScope = provider.CreateAsyncScope();
        await using var secondScope = provider.CreateAsyncScope();
        var registration = provider.GetRequiredService<ProjectorRegistration>();

        // Act
        var first = registration.Resolve(firstScope.ServiceProvider);
        var second = registration.Resolve(secondScope.ServiceProvider);

        // Assert
        Assert.Same(firstScope.ServiceProvider.GetRequiredService<CassieProjectionStore>(), first.Store);
        Assert.Same(secondScope.ServiceProvider.GetRequiredService<CassieProjectionStore>(), second.Store);
        Assert.NotSame(first.Store, second.Store);
    }

    /// <summary>Read-only clients may serve queries, but an enabled worker needs a writable projection store.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ShouldRejectWorkerStartupGivenReadOnlyCassieWritePort(bool versioned)
    {
        // Arrange
        var services = new ServiceCollection();
        _ = services.AddSingleton<IDomainEventReader>(new InMemoryEventStore());
        var identity = versioned ? DeclaredIdentity : Identity;
        _ = services.AddScoped<CassieProjectionStore>(scope =>
        {
            var database = scope.GetRequiredService<CassieProjectionDatabase>();
            return versioned ? new DeclaredRepository(database, identity) : new ProbeRepository(database, "Probe");
        });
        _ = services.AddPortia().AddCassie(UnreachableServer, readOnly: true)
            .AddTestProjector<TypedProbeProjector, CassieProjectionStore>(new ProjectorIdentity(identity))
            .AddWorkers().UseSingleProcessWorkloads();
        await using var provider = services.BuildServiceProvider();
        var worker = provider.GetServices<IHostedService>().OfType<BackgroundService>().OfType<IHostedLifecycleService>().Single();

        // Act
        var error = await Record.ExceptionAsync(() => worker.StartingAsync(TestContext.Current.CancellationToken));

        // Assert
        var failure = Assert.IsType<InvalidOperationException>(error);
        Assert.Contains(identity.ComponentName, failure.Message, StringComparison.Ordinal);
        Assert.Contains("read-only", failure.Message, StringComparison.Ordinal);
    }

    /// <summary>Schema requirements validate the target builder.</summary>
    [Fact]
    public void ShouldRejectNullBuilderGivenRequiredCassieSchema()
    {
        // Arrange
        PortiaBuilder builder = null!;

        // Act
        var error = Record.Exception(() => builder.RequireCassieSchema("accounts"));

        // Assert
        Assert.Equal("builder", Assert.IsType<ArgumentNullException>(error).ParamName);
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

        await using var repository = new ProbeRepository(database, "Probe");

        // Act
        var failure = Record.Exception(() => repository.Write(new ProjectionWriteBatch(Identity)));

        // Assert
        Assert.False(Diagnose(Assert.IsType<ArgumentException>(failure)).IsTransient);
    }

    /// <summary>A repository constructed for another projector stops the host before any batch runs.</summary>
    [Fact]
    public async Task ShouldRejectStartupGivenRepositoryNamedForAnotherProjector()
    {
        // Arrange
        var services = new ServiceCollection();
        _ = services.AddSingleton<IDomainEventReader>(new InMemoryEventStore());
        _ = services.AddScoped<CassieProjectionStore>(sp =>
            new ProbeRepository(sp.GetRequiredService<CassieProjectionDatabase>(), "SomethingElse"));
        _ = services.AddPortia().AddCassie(UnreachableServer)
            .AddCassieSchema("Probe", static (_, _) => ValueTask.CompletedTask)
            .RequireCassieSchema("Probe")
            .AddTestProjector<TypedProbeProjector, CassieProjectionStore>(new ProjectorIdentity(Identity))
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

    /// <summary>A mismatched generation or source fails before connecting to Cassie.</summary>
    [Theory]
    [InlineData("other-tenant", 2)]
    [InlineData("misuse", 1)]
    public async Task ShouldRejectStartupGivenMismatchedVersionedIdentity(string realm, long version)
    {
        // Arrange
        var services = new ServiceCollection();
        var configured = CheckpointIdentity.ForVersion(DeclaredIdentity.ComponentName,
            EventStreamPattern.ForPattern(realm, "accounts"), version);
        _ = services.AddSingleton<IDomainEventReader>(new InMemoryEventStore());
        _ = services.AddScoped<CassieProjectionStore>(scope =>
            new DeclaredRepository(scope.GetRequiredService<CassieProjectionDatabase>(), DeclaredIdentity));
        _ = services.AddPortia().AddCassie(UnreachableServer)
            .AddTestProjector<TypedProbeProjector, CassieProjectionStore>(new ProjectorIdentity(configured, ProjectionRebuildStrategy.InPlace))
            .AddWorkers().UseSingleProcessWorkloads();
        await using var provider = services.BuildServiceProvider();
        var worker = Assert.IsAssignableFrom<IHostedLifecycleService>(
            Assert.Single(provider.GetServices<IHostedService>().OfType<BackgroundService>()));

        // Act
        var error = await Record.ExceptionAsync(() => worker.StartingAsync(TestContext.Current.CancellationToken));

        // Assert
        var failure = Assert.IsType<InvalidOperationException>(error);
        Assert.Contains(DeclaredIdentity.ComponentName, failure.Message, StringComparison.Ordinal);
        Assert.Contains(nameof(CassieProjectionStore), failure.Message, StringComparison.Ordinal);
        Assert.Contains("bound to", failure.Message, StringComparison.Ordinal);
    }

    /// <summary>The hosted projector and Cassie must agree on the rebuild strategy.</summary>
    [Fact]
    public async Task ShouldRejectStartupGivenSideBySideDeclarationForCassie()
    {
        // Arrange
        var services = new ServiceCollection();
        _ = services.AddSingleton<IDomainEventReader>(new InMemoryEventStore());
        _ = services.AddScoped<CassieProjectionStore>(scope =>
            new DeclaredRepository(scope.GetRequiredService<CassieProjectionDatabase>(), DeclaredIdentity));
        _ = services.AddPortia().AddCassie(UnreachableServer)
            .AddTestProjector<TypedProbeProjector, CassieProjectionStore>(new ProjectorIdentity(DeclaredIdentity))
            .AddWorkers().UseSingleProcessWorkloads();
        await using var provider = services.BuildServiceProvider();
        var worker = Assert.IsAssignableFrom<IHostedLifecycleService>(
            Assert.Single(provider.GetServices<IHostedService>().OfType<BackgroundService>()));

        // Act
        var error = await Record.ExceptionAsync(() => worker.StartingAsync(TestContext.Current.CancellationToken));

        // Assert
        var failure = Assert.IsType<InvalidOperationException>(error);
        Assert.Contains(DeclaredIdentity.ComponentName, failure.Message, StringComparison.Ordinal);
        Assert.Contains("SideBySide", failure.Message, StringComparison.Ordinal);
        Assert.Contains("InPlace", failure.Message, StringComparison.Ordinal);
    }

    /// <summary>Dependency declarations are validated before connecting to Cassie.</summary>
    [Fact]
    public async Task ShouldRejectJoinGivenIncompatibleDependencies()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var source = new CassieDataSource(UnreachableServer);
        using var first = new CassieProjectionDatabase(source);
        using var second = new CassieProjectionDatabase(source);
        await using var primary = new DeclaredRepository(first, DeclaredIdentity);
        await using var foreign = new DeclaredRepository(second, DeclaredIdentity);
        await using var unversioned = new ProbeRepository(first, "Probe");

        // Act
        var wrongDatabase = await Record.ExceptionAsync(() => primary.JoinAsync([foreign], ct).AsTask());
        var missingVersion = await Record.ExceptionAsync(() => primary.JoinAsync([unversioned], ct).AsTask());
        var nullMember = await Record.ExceptionAsync(() => primary.JoinAsync([null!], ct).AsTask());

        // Assert
        Assert.Equal("dependsOn", Assert.IsType<ArgumentException>(wrongDatabase).ParamName);
        Assert.Equal("dependsOn", Assert.IsType<ArgumentException>(missingVersion).ParamName);
        Assert.Equal("dependsOn", Assert.IsType<ArgumentException>(nullMember).ParamName);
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
        : CassieProjectionStore(database, componentName)
    {
        public void Write(ProjectionWriteBatch batch) => CreateCommand(batch, "SELECT 1").Dispose();
    }

    static readonly CheckpointIdentity DeclaredIdentity = CheckpointIdentity.ForVersion("declared", Identity.Pattern, 2);

    internal sealed class DeclaredRepository(CassieProjectionDatabase database, CheckpointIdentity identity)
        : CassieProjectionStore(database, new ProjectorIdentity(identity, ProjectionRebuildStrategy.InPlace), ["declared"], static (_, _) => ValueTask.CompletedTask)
    {
        public ValueTask<Result<int>> JoinAsync(IReadOnlyCollection<CassieProjectionStore> dependsOn, CancellationToken ct) =>
            ReadVersionedAsync(static (_, _) => ValueTask.FromResult(1), dependsOn, ct);
    }

    internal sealed class TypedProbeProjector(CassieProjectionStore repository)
        : IProjectorHandler<ValueChanged>
    {
        public CassieProjectionStore Repository { get; } = repository;

        public ValueTask<Result> HandleAsync(IProjectorContext<ValueChanged> context, CancellationToken ct) =>
            ValueTask.FromResult(Result.Success);
    }
}
