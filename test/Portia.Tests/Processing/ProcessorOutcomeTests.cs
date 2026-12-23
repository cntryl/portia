using System.Runtime.CompilerServices;
using Microsoft.Extensions.Hosting;
using static Cntryl.Portia.ProcessorOutcomeFixture;

namespace Cntryl.Portia;

/// <summary>Verifies how processors report failures, cleanup and committed progress.</summary>
public sealed partial class ProcessorOutcomeTests
{
    /// <summary>Stops dispatch on a failed result and resumes from the last committed progress.</summary>
    [Theory]
    [InlineData(true, 1, false)]
    [InlineData(true, 2, false)]
    [InlineData(false, 0, false)]
    [InlineData(false, 1, false)]
    [InlineData(false, 2, false)]
    [InlineData(true, 1, true)]
    [InlineData(true, 2, true)]
    [InlineData(false, 0, true)]
    [InlineData(false, 1, true)]
    [InlineData(false, 2, true)]
    public async Task ShouldStopDispatchAndResumeAtCommittedProgressGivenFailedResult(
        bool projection,
        int mode,
        bool transient
    )
    {
        // Arrange
        var source = await SeedAsync();
        var conflict = RequestError.Conflict("private failure", transient);
        var state = new State { Error = conflict };
        // A single-event reactor keeps the events it handled before the failure. The others replay the batch.
        var single = !projection && mode == 0;
        var committed = single ? new ProjectionCheckpoint(await source.CursorAfterAsync(Source, 1)) : ProjectionCheckpoint.Start;

        // Act
        var error = await Record.ExceptionAsync(() => RunAsync(source, state, projection, mode));
        var failedCheckpoint = state.Checkpoint;
        var failedSeen = state.Seen.ToArray();
        var failedValue = state.Value;
        var failedDisposals = state.Disposals;
        state.Error = null;
        await RunAsync(source, state, projection, mode);

        // Assert
        var failure = Assert.IsType<ProcessorFailureException>(error);
        Assert.Same(conflict, failure.Error);
        Assert.Equal(transient, failure.IsTransient);
        Assert.Equal(ProcessorFailureStage.Handling, failure.Stage);
        Assert.Equal("outcomes", failure.Identity.ComponentName);
        Assert.Equal(failedCheckpoint, failure.Checkpoint);
        Assert.Equal(committed, failure.Checkpoint);
        Assert.Equal(single ? 1UL : 0UL, failure.FirstSource?.ResourceOffset);
        Assert.Equal(single ? 1UL : 2UL, failure.LastSource?.ResourceOffset);
        Assert.Equal([1, 2], failedSeen);
        Assert.Equal(projection ? 0 : 3, failedValue);
        Assert.DoesNotContain("private failure", failure.Message, StringComparison.Ordinal);

        if (projection)
            Assert.Equal(1, failedDisposals);

        if (!projection && mode == 2)
        {
            Assert.Equal(5, state.EffectIds.Count);
            Assert.Equal(3, state.EffectIds.Distinct().Count());
            Assert.Equal(state.EffectIds.Take(2), state.EffectIds.Skip(2).Take(2));
        }

        Assert.Equal(await source.CursorAfterAsync(Source, 3), state.Checkpoint.Cursor);
        Assert.Equal(projection ? 6 : single ? 8 : 9, state.Value);
        Assert.Equal(single ? [1, 2, 2, 3] : [1, 2, 1, 2, 3], state.Seen);
    }

    /// <summary>Keeps the original exception and its source when a handler throws.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ShouldRetainOriginalFailureAndSourceGivenThrownException(bool projection)
    {
        // Arrange
        var original = new IOException("source service failed");

        // Act
        var state = new State { Exception = original };

        // Assert
        var failure =
            await Assert.ThrowsAsync<ProcessorFailureException>(async () =>
                await RunAsync(await SeedAsync(), state, projection, 1));

        Assert.Same(original, failure.InnerException);
        Assert.True(failure.IsTransient);
        Assert.Equal(ProcessorFailureStage.Handling, failure.Stage);
        Assert.Equal(ProjectionCheckpoint.Start, state.Checkpoint);
        Assert.Equal([1, 2], state.Seen);
    }

    /// <summary>Leaves progress unchanged when a handler returns an uninitialized result.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ShouldNotAdvanceProgressGivenUninitializedResult(bool projection)
    {
        // Arrange
        var state = new State { ReturnDefault = true };

        // Act
        var error = await Record.ExceptionAsync(async () => await RunAsync(await SeedAsync(), state, projection, 1));

        // Assert
        var failure = Assert.IsType<ProcessorFailureException>(error);
        Assert.IsType<InvalidOperationException>(failure.InnerException);
        Assert.Equal(ProcessorFailureStage.Handling, failure.Stage);
        Assert.Equal(ProjectionCheckpoint.Start, state.Checkpoint);
        Assert.Equal([1, 2], state.Seen);
    }

    /// <summary>Stops without retry and names the processor when a handler returns an uninitialized result.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ShouldStopWithoutRetryAndNameProcessorGivenUninitializedResult(bool projection)
    {
        // Arrange
        var state = new State { ReturnDefault = true };

        // Act
        var error = await Record.ExceptionAsync(async () => await RunAsync(await SeedAsync(), state, projection, 1));

        // Assert
        var failure = Assert.IsType<ProcessorFailureException>(error);
        Assert.False(failure.IsTransient);
        Assert.Contains("uninitialized Result", failure.InnerException!.Message, StringComparison.Ordinal);
        Assert.Contains(projection ? "Projection" : "Reaction", failure.InnerException.Message,
            StringComparison.Ordinal);
    }

    /// <summary>Reports the handler failure, not the cleanup failure that follows it.</summary>
    [Fact]
    public async Task ShouldKeepHandlerFailureGivenCleanupFailure()
    {
        // Arrange
        var cleanup = new IOException("cleanup failed");

        // Act
        var state = new State { Error = RequestError.Validation("bad event"), DisposeException = cleanup };

        // Assert
        var failure =
            await Assert.ThrowsAsync<ProcessorFailureException>(async () =>
                await RunAsync(await SeedAsync(), state, true, 1));

        Assert.Same(state.Error, failure.Error);
        Assert.Same(cleanup, failure.CleanupException);
        Assert.False(failure.IsTransient);
        Assert.Equal(0, state.Value);
        Assert.Equal(ProjectionCheckpoint.Start, state.Checkpoint);
    }

    /// <summary>Reports the committed checkpoint when cleanup fails after the commit.</summary>
    [Fact]
    public async Task ShouldReportConfirmedCheckpointGivenCleanupAfterCommit()
    {
        // Arrange
        var events = await SeedAsync();
        var cleanup = new IOException("cleanup failed");

        // Act
        var state = new State { DisposeException = cleanup };

        // Assert
        var failure =
            await Assert.ThrowsAsync<ProcessorFailureException>(async () =>
                await RunAsync(events, state, true, 1));

        Assert.Equal(ProcessorFailureStage.Disposing, failure.Stage);
        Assert.Same(cleanup, failure.InnerException);
        Assert.Equal(state.Checkpoint, failure.Checkpoint);
        Assert.Equal(await events.CursorAfterAsync(Source, 3), state.Checkpoint.Cursor);
        Assert.Equal(6, state.Value);
    }

    /// <summary>Carries the resume checkpoint on a source read failure.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ShouldCarryResumeCheckpointGivenSourceReadFailure(bool projection)
    {
        // Arrange
        var original = new IOException("reader failed");
        var cleanup = new IOException("reader initialization cleanup failed");
        original.Data["Portia.CleanupException"] = cleanup;

        // Act
        var state = new State { Checkpoint = new ProjectionCheckpoint(new EventCursor("previous")) };

        // Assert
        var failure =
            await Assert.ThrowsAsync<ProcessorFailureException>(() =>
                RunAsync(new FailedReader(original), state, projection, 1));

        Assert.Same(original, failure.InnerException);
        Assert.Equal(ProcessorFailureStage.Reading, failure.Stage);
        Assert.Same(cleanup, failure.CleanupException);
        Assert.Equal(state.Checkpoint, failure.Checkpoint);
        Assert.Null(failure.FirstSource);
        Assert.Null(failure.LastSource);
    }

    /// <summary>Hosting stops on permanent results and retries transient ones.</summary>
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task ShouldStopOrRetryGivenHostedPermanentOrTransientResults(bool projection, bool transient)
    {
        // Arrange
        var events = await SeedAsync();
        var state = new State { Projection = projection, Error = RequestError.Conflict("unavailable", transient) };
        var clock = new ManualTestClock();
        var services = new ServiceCollection();
        services.AddScoped(_ => state);
        services.AddSingleton<IProjectionCheckpointStore>(state);
        services.AddSingleton<TimeProvider>(clock);
        services.AddSingleton<IDomainEventReader>(events);
        var portia = services.AddPortia();
        _ = (projection
                ? portia.AddProjector<GroupedProjection, ProcessorOutcomeFixture.State>(new CheckpointIdentity("outcomes", GroupedProjection.Source))
                : portia.AddReactor<GroupedReaction>("outcomes", GroupedReaction.Source))
            .AddWorkers().UseSingleProcessWorkloads();

        // Act
        await using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });

        // Assert
        var worker = Assert.Single(provider.GetServices<IHostedService>().OfType<BackgroundService>());

        try
        {
            await worker.StartAsync(TestContext.Current.CancellationToken);

            if (transient)
            {
                Assert.Equal(TimeSpan.FromSeconds(1), await clock.WaitForDelayAsync(TestContext.Current.CancellationToken));
                Assert.Equal(ProjectionCheckpoint.Start, state.Checkpoint);
                state.Error = null;
                clock.Advance(TimeSpan.FromSeconds(1));
                Assert.Equal(TimeSpan.FromSeconds(1), await clock.WaitForDelayAsync(TestContext.Current.CancellationToken));
                Assert.Equal(await events.CursorAfterAsync(Source, 3), state.Checkpoint.Cursor);
                Assert.Equal([1, 2, 1, 2, 3], state.Seen);
                Assert.Equal(2, state.Loads);
            }
            else
            {
                var terminal = await Assert.ThrowsAsync<WorkloadFailureException>(() =>
                    worker.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken));
                Assert.Equal(1, terminal.Attempts);
                var failure = Assert.IsType<ProcessorFailureException>(terminal.InnerException);
                Assert.Same(state.Error, failure.Error);
                Assert.Equal(ProjectionCheckpoint.Start, state.Checkpoint);
                Assert.Equal(1, state.Loads);
            }
        }
        finally
        {
            if (transient)
                await worker.StopAsync(TestContext.Current.CancellationToken);

            worker.Dispose();
        }
    }

    /// <summary>Hosting honours the exception classification and keeps the cause.</summary>
    [Theory]
    [InlineData(true, true, 0)]
    [InlineData(false, true, 0)]
    [InlineData(true, false, 0)]
    [InlineData(false, false, 0)]
    [InlineData(true, true, 1)]
    [InlineData(false, true, 1)]
    [InlineData(true, false, 1)]
    [InlineData(false, false, 1)]
    [InlineData(true, true, 2)]
    [InlineData(false, true, 2)]
    [InlineData(true, false, 2)]
    [InlineData(false, false, 2)]
    [InlineData(true, true, 3)]
    [InlineData(false, true, 3)]
    [InlineData(true, false, 3)]
    [InlineData(false, false, 3)]
    public async Task ShouldRespectClassificationAndRetainCauseGivenHostedException(
        bool projection,
        bool transient,
        int kind
    )
    {
        // Arrange
        Exception original = kind switch
        {
            1 => new ProviderException(transient),
            2 => new RequestGuardException(RequestError.Conflict("guard rejected", transient)),
            3 => new RequestAuthorizationException(RequestError.Forbidden("authorization rejected", transient)),
            _ => transient
                ? new IOException("dependency unavailable")
                : new NotSupportedException("unsupported operation")
        };
        var state = new State { Projection = projection, Exception = original };
        var clock = new ManualTestClock();
        var services = new ServiceCollection();
        services.AddScoped(_ => state);
        services.AddSingleton<IProjectionCheckpointStore>(state);
        services.AddSingleton<TimeProvider>(clock);
        services.AddSingleton<IDomainEventReader>(await SeedAsync());
        var portia = services.AddPortia();
        _ = (projection
                ? portia.AddProjector<GroupedProjection, ProcessorOutcomeFixture.State>(new CheckpointIdentity("outcomes", GroupedProjection.Source),
                    options => options.FailureAttemptLimit = 2)
                : portia.AddReactor<GroupedReaction>("outcomes", GroupedReaction.Source,
                    options => options.FailureAttemptLimit = 2))
            .AddWorkers().UseSingleProcessWorkloads();

        // Act
        await using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });

        // Assert
        var worker = Assert.Single(provider.GetServices<IHostedService>().OfType<BackgroundService>());

        try
        {
            await worker.StartAsync(TestContext.Current.CancellationToken);

            if (transient)
            {
                // The single-process coordinator owns a one-second reconcile timer beside the workload's
                // one-second failure back-off, and scheduling order between them is not fixed. Advancing
                // once for whichever came first can leave the back-off unscheduled and never elapsing,
                // so advance for each delay until the retry has run and the worker has ended.
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                var ended = worker.ExecuteTask!;

                while (!ended.IsCompleted)
                {
                    var scheduled = clock.WaitForDelayAsync(deadline.Token);

                    if (await Task.WhenAny(ended, scheduled) == ended)
                    {
                        break;
                    }


                    Assert.Equal(TimeSpan.FromSeconds(1), await scheduled);
                    clock.Advance(TimeSpan.FromSeconds(1));
                }
            }


            var terminal =
                await Assert.ThrowsAsync<WorkloadFailureException>(() =>
                    worker.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken));
            Assert.Equal(transient ? 2 : 1, terminal.Attempts);
            var failure = Assert.IsType<ProcessorFailureException>(terminal.InnerException);
            Assert.Same(original, failure.InnerException);
            Assert.Equal(ProjectionCheckpoint.Start, state.Checkpoint);
            Assert.Equal(transient ? 2 : 1, state.Loads);
        }
        finally
        {
            worker.Dispose();
        }
    }

    /// <summary>Typed contexts share metadata within a transaction and not across transactions.</summary>
    [Fact]
    public async Task ShouldShareMetadataWithinTransactionOnlyGivenTypedContexts()
    {
        // Arrange
        var state = new State();

        // Act
        _ = await new ProjectorRunner(await SeedAsync()).RunAsync(Projector(new GroupedProjection(state), state, generation: "candidate"),
            ProjectionCheckpoint.Start, new ProjectionRunOptions { MaxBatchSize = 2 }, TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(3, state.Contexts.Count);
        Assert.Same(state.Contexts[0].Batch, state.Contexts[1].Batch);
        Assert.NotSame(state.Contexts[1].Batch, state.Contexts[2].Batch);
        Assert.NotSame(state.Contexts[0], state.Contexts[1]);
        Assert.All(state.Contexts, context =>
        {
            Assert.Same(context.Trigger, context.Source.Event);
            Assert.Same(context.Batch.Identity, context.Identity);
            Assert.True(context.IsRebuild);
            Assert.Equal("candidate", context.Identity.RebuildId);
        });
        var first = state.Contexts[0];
        _ = Assert.Throws<ArgumentException>(() =>
            new ProjectorContext<Changed>(new Changed(1), first.Source, first.Batch));
    }

    /// <summary>Keeps the declared failure when source cleanup also fails.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ShouldKeepDeclaredFailureGivenSourceCleanupFailure(bool projection)
    {
        // Arrange
        var cleanup = new IOException("source cleanup failed");
        var transactionCleanup = new IOException("transaction cleanup failed");
        var state = new State
        {
            Error = RequestError.Validation("bad event"),
            DisposeException = projection ? transactionCleanup : null
        };

        // Act
        var source = new CleanupReader(await SeedAsync(), cleanup);

        // Assert
        var failure = await Assert.ThrowsAsync<ProcessorFailureException>(() => RunAsync(source, state, projection, 1));

        Assert.Same(state.Error, failure.Error);
        Assert.False(failure.IsTransient);
        Assert.Equal(ProcessorFailureStage.Handling, failure.Stage);
        Assert.Equal(ProjectionCheckpoint.Start, state.Checkpoint);

        if (projection)
        {
            Assert.Equal([transactionCleanup, cleanup],
                Assert.IsType<AggregateException>(failure.CleanupException).InnerExceptions);
        }
        else
        {
            Assert.Same(cleanup, failure.CleanupException);
        }
    }

    /// <summary>Reports confirmed progress when source cleanup fails after success.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ShouldReportConfirmedProgressGivenSourceCleanupAfterSuccess(bool projection)
    {
        // Arrange
        var events = await SeedAsync();
        var cleanup = new IOException("source cleanup failed");
        var state = new State();

        // Act
        var source = new CleanupReader(events, cleanup);

        // Assert
        var failure = await Assert.ThrowsAsync<ProcessorFailureException>(() => RunAsync(source, state, projection, 1));

        Assert.Equal(ProcessorFailureStage.Disposing, failure.Stage);
        Assert.Same(cleanup, failure.InnerException);
        Assert.Equal(state.Checkpoint, failure.Checkpoint);
        Assert.Equal(await events.CursorAfterAsync(Source, 3), state.Checkpoint.Cursor);
    }

    static async Task RunAsync(IDomainEventReader source, State state, bool projection, int mode)
    {
        state.Projection = projection;

        if (projection)
        {
            var component = mode == 2
                ? Projector(new BulkProjection(state), state)
                : Projector(new GroupedProjection(state), state);
            _ = await new ProjectorRunner(source).RunAsync(component, state.Checkpoint);
        }
        else if (mode == 2)
        {
            var services = new ServiceCollection();
            _ = services.AddScoped(_ => state).AddSingleton<IProjectionCheckpointStore>(state);
            _ = services.AddPortia().AddReactor<BulkReaction>("outcomes", Source);
            using var provider = services.BuildServiceProvider();
            using var scope = provider.CreateScope();
            var component = scope.ServiceProvider.GetRequiredService<ReactorRegistration>().Resolve(scope.ServiceProvider);
            _ = await new ReactorRunner(source).RunAsync(component, state.Checkpoint);
        }
        else
        {
            var component = mode == 0
                ? TestProcessors.Reactor(new SingleReaction(state), state, Source, "outcomes")
                : TestProcessors.Reactor(new GroupedReaction(state), state, Source, "outcomes");
            _ = await new ReactorRunner(source).RunAsync(component, state.Checkpoint);
        }
    }

    static readonly EventStreamPattern Source = EventStreamPattern.ForPattern("outcome-source");

    static Projector Projector<T>(T handler, State state, string? generation = null) where T : class, IProjector =>
        TestProcessors.Projector(handler, state, Source, "outcomes", generation);

    static async Task<InMemoryEventStore> SeedAsync()
    {
        var store = new InMemoryEventStore();
        var id = Uuid.CreateVersion4();
        await store.AppendAsync(new EventStreamAddress("outcome-source", "events", id.ToString()), 0,
        [
            DomainEventSeed.Attach(new Changed(1), id, 1), DomainEventSeed.Attach(new Changed(2), id, 2),
            DomainEventSeed.Attach(new Changed(3), id, 3)
        ]);
        return store;
    }

    sealed class ProviderException(bool transient) : System.Data.Common.DbException
    {
        public override bool IsTransient => transient;
    }

    sealed class CleanupReader(IDomainEventReader source, Exception cleanup) : IDomainEventReader
    {
        public IAsyncEnumerable<DomainEventRecord> ReadAsync(
            EventStreamAddress stream,
            ulong fromOffset,
            CancellationToken ct
        ) => throw new NotSupportedException();

        public IAsyncEnumerable<DomainEventRecord> ReadAsync(
            EventStreamPattern pattern,
            EventCursor cursor,
            CancellationToken ct
        ) =>
            new Records(source.ReadAsync(pattern, cursor, ct), cleanup);

        sealed class Records(IAsyncEnumerable<DomainEventRecord> source, Exception cleanup)
            : IAsyncEnumerable<DomainEventRecord>
        {
            public IAsyncEnumerator<DomainEventRecord>
                GetAsyncEnumerator(CancellationToken cancellationToken = default) =>
                new Cursor(source.GetAsyncEnumerator(cancellationToken), cleanup);
        }

        sealed class Cursor(IAsyncEnumerator<DomainEventRecord> source, Exception cleanup)
            : IAsyncEnumerator<DomainEventRecord>
        {
            public DomainEventRecord Current => source.Current;
            public ValueTask<bool> MoveNextAsync() => source.MoveNextAsync();

            public async ValueTask DisposeAsync()
            {
                await source.DisposeAsync();
                throw cleanup;
            }
        }
    }

    sealed class FailedReader(Exception error) : IDomainEventReader
    {
        public IAsyncEnumerable<DomainEventRecord> ReadAsync(
            EventStreamAddress stream,
            ulong fromOffset,
            CancellationToken ct
        ) => throw new NotSupportedException();

        public async IAsyncEnumerable<DomainEventRecord> ReadAsync(
            EventStreamPattern pattern,
            EventCursor cursor,
            [EnumeratorCancellation] CancellationToken ct
        )
        {
            await Task.FromException(error);
            yield break;
        }
    }
}
