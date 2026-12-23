namespace Cntryl.Portia;

/// <summary>Exercises the hosted retry boundary when pass-scope cleanup throws.</summary>
public sealed class RetryAuditTests
{
    /// <summary>Runtime failure decisions log safe provider metadata without the original exception.</summary>
    [Fact]
    public async Task ShouldLogSafeMetadataGivenHostedProviderFailure()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var cause = new Cntryl.Cassie.CassieException("private-provider-message", "42P01");
        var wrapped = new ProcessorFailureException(Identity, ProjectionCheckpoint.Start,
            ProcessorFailureStage.Handling, innerException: cause);
        var descriptor = new AuditDescriptor(run: (_, _) => ValueTask.FromException<ProjectionPassResult>(wrapped));
        var logger = new CapturingLogger<PortiaWorkloadService>();
        await using var provider = Provider(new DisposalProbe { Fail = false });
        using var worker = Worker(provider, descriptor, attempts: 1, logger: logger);

        // Act
        await worker.StartAsync(ct);
        var error = await Record.ExceptionAsync(() => worker.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(3), ct));

        // Assert
        Assert.IsType<WorkloadFailureException>(error);
        var entry = Assert.Single(logger.Entries, e => e.EventId.Id == 2001);
        Assert.Contains(cause.GetType().FullName!, entry.Message, StringComparison.Ordinal);
        Assert.Contains("42P01", entry.Message, StringComparison.Ordinal);
        Assert.All(logger.Entries, e =>
        {
            Assert.Null(e.Exception);
            Assert.DoesNotContain("private-provider-message", e.Message, StringComparison.Ordinal);
        });
    }

    /// <summary>A permanent failure stops the workload on its first attempt.</summary>
    /// <param name="reactor">Whether the hosted processor is a reactor instead of a projector.</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ShouldHonorPermanentFailureGivenHostedProcessor(bool reactor)
    {
        // Arrange
        var original = Failure(transient: false);
        var descriptor = new AuditDescriptor(kind: reactor ? ProcessorKinds.Reactor : ProcessorKinds.Projector,
            run: (_, _) => ValueTask.FromException<ProjectionPassResult>(original));
        await using var provider = Provider(new DisposalProbe { Fail = false });
        using var worker = Worker(provider, descriptor, attempts: 3);

        // Act
        await worker.StartAsync(TestContext.Current.CancellationToken);
        var error = await Record.ExceptionAsync(() => worker.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(3),
            TestContext.Current.CancellationToken));

        // Assert
        Assert.Equal(1, descriptor.Runs);
        var terminal = Assert.IsType<WorkloadFailureException>(error);
        Assert.Equal(1, terminal.Attempts);
        Assert.Same(original, terminal.InnerException);
    }

    /// <summary>A fatal failure is never retried, even when something retryable wraps it.</summary>
    /// <param name="wrapped">Whether a retryable exception wraps the fatal one.</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ShouldStopWithoutRetryGivenFatalFailure(bool wrapped)
    {
        // Arrange
        var fatal = new InsufficientExecutionStackException("synthetic fatal failure");
        Exception injected = wrapped ? new IOException("failed pass", fatal) : fatal;
        var descriptor = new AuditDescriptor(run: (_, _) => ValueTask.FromException<ProjectionPassResult>(injected));
        await using var provider = Provider(new DisposalProbe { Fail = false });
        using var worker = Worker(provider, descriptor, attempts: 3);

        // Act
        await worker.StartAsync(TestContext.Current.CancellationToken);
        var error = await Record.ExceptionAsync(() => worker.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(3),
            TestContext.Current.CancellationToken));

        // Assert
        Assert.Equal(1, descriptor.Runs);
        Assert.Same(injected, Assert.IsType<WorkloadFailureException>(error).InnerException);
    }

    /// <summary>Fatal exceptions stay terminal when processor layers wrap them.</summary>
    /// <param name="kind">The fatal exception to wrap.</param>
    [Theory]
    [InlineData("memory")]
    [InlineData("stack")]
    [InlineData("program")]
    [InlineData("access")]
    public void ShouldClassifyWrappedFatalFailureAsPermanentGivenProcessorFailure(string kind)
    {
        // Arrange
#pragma warning disable CA2201 // Synthetic fatal exceptions exercise classification without runtime exhaustion.
        Exception fatal = kind switch
        {
            "memory" => new OutOfMemoryException("synthetic memory failure"),
            "stack" => new InsufficientExecutionStackException(),
            "program" => new InvalidProgramException(),
            "access" => new AccessViolationException(),
            _ => throw new ArgumentOutOfRangeException(nameof(kind))
        };
#pragma warning restore CA2201
        var failure = new ProcessorFailureException(Identity, ProjectionCheckpoint.Start,
            ProcessorFailureStage.Reading, innerException: new InvalidOperationException("processor wrapper", fatal));

        // Act
        var isTransient = failure.IsTransient;

        // Assert
        Assert.False(isTransient);
    }

    /// <summary>A transient failure enters backoff and the next pass resumes processing.</summary>
    /// <param name="reactor">Whether the hosted processor is a reactor instead of a projector.</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ShouldRetryTransientFailureGivenHostedProcessor(bool reactor)
    {
        // Arrange
        var original = Failure(transient: true);
        var descriptor = new AuditDescriptor(kind: reactor ? ProcessorKinds.Reactor : ProcessorKinds.Projector,
            run: (run, _) => run == 1
                ? ValueTask.FromException<ProjectionPassResult>(original)
                : ValueTask.FromResult(default(ProjectionPassResult)));
        await using var provider = Provider(new DisposalProbe { Fail = false });
        using var worker = Worker(provider, descriptor, attempts: 3);
        await worker.StartAsync(TestContext.Current.CancellationToken);

        // Act
        await WaitAsync(() => descriptor.Runs >= 2, TestContext.Current.CancellationToken);
        await worker.StopAsync(TestContext.Current.CancellationToken);

        // Assert
        Assert.True(descriptor.Runs >= 2);
        Assert.False(worker.ExecuteTask!.IsFaulted);
    }

    /// <summary>Repeated transient failures consume exactly the configured retry budget.</summary>
    /// <param name="reactor">Whether the hosted processor is a reactor instead of a projector.</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ShouldExhaustRetryBudgetGivenHostedProcessor(bool reactor)
    {
        // Arrange
        var original = Failure(transient: true);
        var descriptor = new AuditDescriptor(kind: reactor ? ProcessorKinds.Reactor : ProcessorKinds.Projector,
            run: (_, _) => ValueTask.FromException<ProjectionPassResult>(original));
        await using var provider = Provider(new DisposalProbe { Fail = false });
        using var worker = Worker(provider, descriptor, attempts: 2);

        // Act
        await worker.StartAsync(TestContext.Current.CancellationToken);
        var error = await Record.ExceptionAsync(() => worker.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(3),
            TestContext.Current.CancellationToken));

        // Assert
        Assert.Equal(2, descriptor.Runs);
        var terminal = Assert.IsType<WorkloadFailureException>(error);
        Assert.Equal(2, terminal.Attempts);
        Assert.Same(original, terminal.InnerException);
    }

    /// <summary>Requested host cancellation interrupts both processor kinds without becoming a failure.</summary>
    /// <param name="reactor">Whether the hosted processor is a reactor instead of a projector.</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ShouldHonorRequestedCancellationGivenHostedProcessor(bool reactor)
    {
        // Arrange
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var descriptor = new AuditDescriptor(kind: reactor ? ProcessorKinds.Reactor : ProcessorKinds.Projector,
            run: async (_, ct) =>
            {
                entered.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                return default;
            });
        await using var provider = Provider(new DisposalProbe { Fail = false });
        using var worker = Worker(provider, descriptor, attempts: 2);
        await worker.StartAsync(TestContext.Current.CancellationToken);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);

        // Act
        var error = await Record.ExceptionAsync(() => worker.StopAsync(TestContext.Current.CancellationToken));

        // Assert
        Assert.Null(error);
        Assert.Equal(1, descriptor.Runs);
        Assert.True(worker.ExecuteTask!.IsCompletedSuccessfully);
    }

    /// <summary>Repeated scope cleanup failures exhaust the pass retry budget.</summary>
    [Fact]
    public async Task ShouldExhaustRetryBudgetGivenRepeatedScopeCleanupFailure()
    {
        // Arrange
        var disposal = new DisposalProbe();
        var descriptor = new AuditDescriptor();
        await using var provider = Provider(disposal);
        using var worker = Worker(provider, descriptor, attempts: 2);
        await worker.StartAsync(TestContext.Current.CancellationToken);

        // Act
        var error = await Record.ExceptionAsync(() => worker.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(3),
            TestContext.Current.CancellationToken));
        await worker.StopAsync(TestContext.Current.CancellationToken);

        // Assert
        Assert.IsType<WorkloadFailureException>(error);
        Assert.Equal(2, disposal.Count);
    }

    /// <summary>The pass failure remains primary when scope cleanup also fails.</summary>
    [Fact]
    public async Task ShouldRetainHandlerErrorGivenScopeCleanupFailure()
    {
        // Arrange
        var disposal = new DisposalProbe();
        var original = new ProcessorFailureException(
            new CheckpointIdentity("audit", EventStreamPattern.ForPattern("test", "events")),
            ProjectionCheckpoint.Start, ProcessorFailureStage.Handling,
            error: RequestError.Validation("handler failure"));
        var descriptor = new AuditDescriptor(original);
        await using var provider = Provider(disposal);
        using var worker = Worker(provider, descriptor, attempts: 3);
        await worker.StartAsync(TestContext.Current.CancellationToken);

        // Act
        var error = await Record.ExceptionAsync(() => worker.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(3),
            TestContext.Current.CancellationToken));
        await worker.StopAsync(TestContext.Current.CancellationToken);

        // Assert
        var terminal = Assert.IsType<WorkloadFailureException>(error);
        Assert.Same(original, terminal.InnerException);
        var diagnostic = Assert.IsType<ProcessorFailureException>(terminal.InnerException);
        Assert.Contains("scope disposal failed", diagnostic.CleanupException?.ToString());
        Assert.Equal(1, disposal.Count);
    }

    static ServiceProvider Provider(DisposalProbe disposal)
    {
        var services = new ServiceCollection();
        _ = services.AddPortia();
        _ = services.AddSingleton<IDomainEventReader>(new InMemoryEventStore());
        _ = services.AddScoped(_ => new FailingScopeService(disposal));
        return services.BuildServiceProvider();
    }

    static PortiaWorkloadService Worker(
        ServiceProvider provider,
        AuditDescriptor descriptor,
        int attempts,
        CapturingLogger<PortiaWorkloadService>? logger = null
    )
    {
        var registration = new WorkloadRegistration(descriptor, "audit", WorkloadScope.Global, options =>
        {
            options.FailureAttemptLimit = attempts;
            options.PollInterval = TimeSpan.FromMilliseconds(1);
            options.MaximumFailureDelay = TimeSpan.FromMilliseconds(5);
        });
        return new PortiaWorkloadService(provider.GetRequiredService<IServiceScopeFactory>(), [registration],
            provider.GetRequiredService<IServiceProviderIsService>(), [new WorkloadLifecycleCoordinator()],
            logger: logger);
    }

    static CheckpointIdentity Identity { get; } = new("audit", EventStreamPattern.ForPattern("test", "events"));

    static ProcessorFailureException Failure(bool transient) => new(
        Identity, ProjectionCheckpoint.Start, ProcessorFailureStage.Handling,
        error: RequestError.Validation("audit failure", transient));

    static async Task WaitAsync(Func<bool> ready, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(3));

        while (!ready())
            await Task.Delay(1, timeout.Token);
    }

    sealed class DisposalProbe
    {
        internal bool Fail { get; init; } = true;
        internal int Count;
    }

    sealed class FailingScopeService(DisposalProbe probe) : IAsyncDisposable
    {
        public ValueTask DisposeAsync()
        {
            Interlocked.Increment(ref probe.Count);
            return probe.Fail
                ? ValueTask.FromException(new IOException("scope disposal failed"))
                : ValueTask.CompletedTask;
        }
    }

    sealed class AuditDescriptor(
        Exception? error = null,
        string kind = ProcessorKinds.Projector,
        Func<int, CancellationToken, ValueTask<ProjectionPassResult>>? run = null) : IWorkloadDescriptor
    {
        static EventStreamPattern Source { get; } = EventStreamPattern.ForPattern("test", "events");
        int _runs;

        public Type ComponentType => typeof(AuditDescriptor);
        public string Kind => kind;
        internal int Runs => Volatile.Read(ref _runs);
        public void Bind(IServiceProvider services, WorkloadIdentity identity, string? componentName) { }
        public EventStreamPattern Pattern(IServiceProvider services) => Source;
        public void Validate(IServiceProvider services, string componentName, ProjectionRunOptions processing) { }
        public ValueTask<ProjectionCheckpoint> LoadCheckpoint(
            IServiceProvider services,
            ProjectionRunOptions options,
            CancellationToken ct
        ) => ValueTask.FromResult(ProjectionCheckpoint.Start);
        public ValueTask<ProjectionPassResult> RunPass(
            IServiceProvider services,
            ProjectionRunOptions options,
            ProjectionCheckpoint? checkpoint,
            CancellationToken ct
        )
        {
            _ = services.GetRequiredService<FailingScopeService>();
            var current = Interlocked.Increment(ref _runs);

            if (run is not null)
                return run(current, ct);

            return error is null
                ? ValueTask.FromResult(default(ProjectionPassResult))
                : ValueTask.FromException<ProjectionPassResult>(error);
        }
        public void Register(IServiceCollection services) { }
    }
}
