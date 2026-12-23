using System.Collections.Concurrent;
using Microsoft.Extensions.Hosting;

namespace Cntryl.Portia;

/// <summary>One default sets the processing options of every reactor that does not choose its own.</summary>
public sealed class ReactorProcessingDefaultTests
{
    static readonly EventStreamPattern Source = EventStreamPattern.ForPattern("test", "reactors");
    static readonly ProjectionRunOptions OneAtATime = new() { MaxBatchSize = 1 };

    /// <summary>Every reactor that leaves its options unset reports the default as its batch size.</summary>
    [Fact]
    public void ShouldApplyDefaultGivenReactorsWithoutProcessingOptions()
    {
        // Arrange
        var services = new ServiceCollection();

        // Act
        _ = services.AddPortia()
            .UseReactorProcessing(OneAtATime)
            .AddReactor<FirstReactor>("first", Source)
            .AddReactor<SecondReactor>("second", Source, options => options.PollInterval = TimeSpan.FromSeconds(5));

        // Assert
        Assert.Equal(1, Registration<FirstReactor>(services).Processing.MaxBatchSize);
        Assert.Equal(1, Registration<SecondReactor>(services).Processing.MaxBatchSize);
    }

    /// <summary>A registration's own options win over the default.</summary>
    [Fact]
    public void ShouldKeepRegistrationOptionsGivenDefault()
    {
        // Arrange
        var services = new ServiceCollection();

        // Act
        _ = services.AddPortia()
            .UseReactorProcessing(OneAtATime)
            .AddReactor<FirstReactor>("first", Source,
                options => options.Processing = new ProjectionRunOptions { MaxBatchSize = 64 });

        // Assert
        Assert.Equal(64, Registration<FirstReactor>(services).Processing.MaxBatchSize);
    }

    /// <summary>A registration that changes one limit keeps the default's other limits.</summary>
    [Fact]
    public void ShouldKeepDefaultBatchSizeGivenRegistrationChangesAnotherLimit()
    {
        // Arrange
        var services = new ServiceCollection();

        // Act
        _ = services.AddPortia()
            .UseReactorProcessing(OneAtATime)
            .AddReactor<FirstReactor>("first", Source,
                options => options.Processing = options.Processing with { MaxEventsPerPass = 100 });

        // Assert
        Assert.Equal(OneAtATime with { MaxEventsPerPass = 100 }, Registration<FirstReactor>(services).Processing);
    }

    /// <summary>The reactor default does not reach projectors, whose batches are bounded by their own store.</summary>
    [Fact]
    public void ShouldLeaveProjectorsUnchangedGivenReactorDefault()
    {
        // Arrange
        var services = new ServiceCollection();

        // Act
        _ = services.AddPortia()
            .UseReactorProcessing(OneAtATime)
            .AddTestProjector<TestProjector>("projector", TestProjector.Source);

        // Assert
        Assert.Equal(ProjectionRunOptions.Default, Registration<TestProjector>(services).Processing);
    }

    /// <summary>Shared setup that runs twice keeps one registration and one default.</summary>
    [Fact]
    public void ShouldAcceptRepeatedSetupGivenEqualDefault()
    {
        // Arrange
        var services = new ServiceCollection();
        void Compose() => services.AddPortia()
            .UseReactorProcessing(new ProjectionRunOptions { MaxBatchSize = 1 })
            .AddReactor<FirstReactor>("first", Source);
        Compose();

        // Act
        var error = Record.Exception(Compose);

        // Assert
        Assert.Null(error);
        Assert.Equal(1, Registration<FirstReactor>(services).Processing.MaxBatchSize);
    }

    /// <summary>A default set too late would miss reactors silently, so it is refused and names one.</summary>
    [Fact]
    public void ShouldRejectDefaultGivenReactorAlreadyRegistered()
    {
        // Arrange
        var builder = new ServiceCollection().AddPortia().AddReactor<FirstReactor>("first", Source);

        // Act
        var error = Record.Exception(() => builder.UseReactorProcessing(OneAtATime));

        // Assert
        Assert.Contains("'first'", Assert.IsType<InvalidOperationException>(error).Message, StringComparison.Ordinal);
    }

    /// <summary>A projector registered first does not depend on the default, so the order is accepted.</summary>
    [Fact]
    public void ShouldAcceptDefaultGivenOnlyProjectorRegistered()
    {
        // Arrange
        var services = new ServiceCollection();
        var builder = services.AddPortia().AddTestProjector<TestProjector>("projector", TestProjector.Source);

        // Act
        _ = builder.UseReactorProcessing(OneAtATime).AddReactor<FirstReactor>("first", Source);

        // Assert
        Assert.Equal(1, Registration<FirstReactor>(services).Processing.MaxBatchSize);
    }

    /// <summary>Two different defaults have no single answer, so the second is refused.</summary>
    [Fact]
    public void ShouldRejectDefaultGivenDifferentDefault()
    {
        // Arrange
        var services = new ServiceCollection();
        var builder = services.AddPortia().UseReactorProcessing(OneAtATime);

        // Act
        var error = Record.Exception(() => builder.UseReactorProcessing(new ProjectionRunOptions { MaxBatchSize = 2 }));

        // Assert
        _ = Assert.IsType<InvalidOperationException>(error);
        _ = builder.AddReactor<FirstReactor>("first", Source);
        Assert.Equal(1, Registration<FirstReactor>(services).Processing.MaxBatchSize);
    }

    /// <summary>An invalid limit is reported where the default is set, not at the first reactor.</summary>
    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void ShouldRejectDefaultGivenNonPositiveBatchSize(int maxBatchSize)
    {
        // Arrange
        var builder = new ServiceCollection().AddPortia();

        // Act
        var error = Record.Exception(() =>
            builder.UseReactorProcessing(new ProjectionRunOptions { MaxBatchSize = maxBatchSize }));

        // Assert
        Assert.Equal(nameof(ProjectionRunOptions.MaxBatchSize),
            Assert.IsType<ArgumentOutOfRangeException>(error).ParamName);
    }

    /// <summary>A hosted worker activated after the shared setup runs batches of the default size.</summary>
    [Fact]
    public async Task ShouldRunBatchesOfDefaultSizeGivenHostedReactor()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var id = Uuid.CreateVersion4();
        var events = new InMemoryEventStore();
        await events.AppendAsync(new EventStreamAddress("test", "reactors", id.ToString()), 0,
            [.. Enumerable.Range(1, 5).Select(value => Committed(new ValueChanged(value), id, (ulong)value))], ct);
        var sizes = new ConcurrentQueue<int>();
        var services = new ServiceCollection();
        _ = services.AddSingleton<IDomainEventReader>(events);
        _ = services.AddSingleton<IProjectionCheckpointStore>(new InMemoryProjectionCheckpointStore());
        _ = services.AddSingleton(sizes);
        _ = services.AddPortia()
            .UseReactorProcessing(new ProjectionRunOptions { MaxBatchSize = 2 })
            .AddReactor<BatchSizeReactor>("sizes", Source,
                options => options.PollInterval = TimeSpan.FromMilliseconds(20));
        _ = services.AddPortia().UseSingleProcessWorkloads().AddWorkers();
        await using var provider = services.BuildServiceProvider();
        var worker = Assert.Single(provider.GetServices<IHostedService>().OfType<PortiaWorkloadService>());

        // Act
        await worker.StartAsync(ct);
        var completed = SpinWait.SpinUntil(() => sizes.Sum() >= 5, TimeSpan.FromSeconds(10));
        await worker.StopAsync(ct);

        // Assert
        Assert.True(completed);
        Assert.Equal([2, 2, 1], sizes);
    }

    static WorkloadRegistration Registration<T>(IServiceCollection services) =>
        Assert.Single(services.Select(item => item.ImplementationInstance).OfType<WorkloadRegistration>(),
            item => item.ComponentType == typeof(T));

    static ValueChanged Committed(ValueChanged ev, Uuid aggregateId, ulong aggregateVersion)
    {
        ev.AttachMetadata(new DomainEventMetadata(Uuid.CreateVersion4(), aggregateId, aggregateVersion, DateTimeOffset.UtcNow));
        return ev;
    }

    internal sealed class FirstReactor : IReactorHandler<ValueChanged>
    {
        public ValueTask<Result> HandleAsync(IReactorContext<ValueChanged> context, CancellationToken ct) =>
            ValueTask.FromResult(Result.Success);
    }

    internal sealed class SecondReactor : IReactorHandler<ValueChanged>
    {
        public ValueTask<Result> HandleAsync(IReactorContext<ValueChanged> context, CancellationToken ct) =>
            ValueTask.FromResult(Result.Success);
    }

    internal sealed class BatchSizeReactor(ConcurrentQueue<int> sizes) : IBatchReactorHandler<ValueChanged>
    {
        public ValueTask<Result> HandleAsync(IReadOnlyList<IReactorContext<ValueChanged>> contexts, CancellationToken ct)
        {
            sizes.Enqueue(contexts.Count);
            return ValueTask.FromResult(Result.Success);
        }
    }
}
