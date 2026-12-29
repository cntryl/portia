namespace Cntryl.Portia;

/// <summary>Verifies recovery and admission after a hosted projection is canceled for pool starvation.</summary>
public sealed class ProjectionAbandonmentTests
{
    /// <summary>Only a clean rollback receives a retry outside the failure budget.</summary>
    /// <param name="cleanup">The cleanup stage that fails, if any.</param>
    [Theory]
    [InlineData("clean")]
    [InlineData("batch")]
    [InlineData("scope")]
    public async Task ShouldRetryWithoutFailureOnlyGivenCleanAbandonment(string cleanup)
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var setup = new ProjectorSetup();
        var failure = new IOException("cleanup failed");
        setup.Store.BeforeCommit = async (_, token) => await Task.Delay(Timeout.InfiniteTimeSpan, token);
        setup.Store.BatchCleanup = cleanup == "batch" ? failure : null;
        setup.Scope.End = () => cleanup == "scope" ? ValueTask.FromException(failure) : ValueTask.CompletedTask;
        await using var provider = await setup.CreateProviderAsync(ct);
        var pass = setup.Pass(provider);
        var transition = new WorkloadPassTransition(pass, provider.GetRequiredService<WorkloadRegistration>(),
            new WorkloadIdentity(TestProjector.Name), setup.Clock, null, null);

        // Act
        var step = transition.StepAsync(true, ct).AsTask();
        await setup.Store.Committing.Task.WaitAsync(Bound, ct);
        var waiting = setup.Admission.EnterAsync([WorkerAdmission.Projections], false, ct);
        setup.Stall();
        var error = await Record.ExceptionAsync(() => step.WaitAsync(Bound, ct));
        using var peer = await waiting.WaitAsync(Bound, ct);

        // Assert
        Assert.Equal(ProjectionCheckpoint.Start, setup.Store.Checkpoint);
        Assert.Equal(0, setup.Store.Commits);

        if (cleanup == "clean")
        {
            Assert.Null(error);
            Assert.Equal(WorkloadPassTransition.Action.Delay, (await step).Next);
            return;
        }

        var terminal = Assert.IsType<WorkloadFailureException>(error);
        Assert.Equal(1, terminal.Attempts);
        var diagnostic = Assert.IsType<ProcessorFailureException>(terminal.InnerException);
        Assert.Equal(ProcessorFailureStage.Disposing, diagnostic.Stage);
        Assert.IsAssignableFrom<OperationCanceledException>(diagnostic.InnerException);
        Assert.Same(failure, diagnostic.CleanupException);
    }

    /// <summary>Cancellation cannot turn a fatal inner failure into a routine retry.</summary>
    [Fact]
    public async Task ShouldKeepFatalInnerFailureGivenAbandonmentCancellation()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var setup = new ProjectorSetup();
        var cause = new InsufficientExecutionStackException("synthetic fatal failure");
        setup.Store.BeforeCommit = async (_, token) =>
        {
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
            }
            catch (OperationCanceledException)
            {
                throw new OperationCanceledException("commit was canceled", cause, token);
            }
        };
        await using var provider = await setup.CreateProviderAsync(ct);
        var pass = setup.Pass(provider);
        var transition = new WorkloadPassTransition(pass, provider.GetRequiredService<WorkloadRegistration>(),
            new WorkloadIdentity(TestProjector.Name), setup.Clock, null, null);

        // Act
        var step = transition.StepAsync(true, ct).AsTask();
        await setup.Store.Committing.Task.WaitAsync(Bound, ct);
        var waiting = setup.Admission.EnterAsync([WorkerAdmission.Projections], false, ct);
        setup.Stall();
        var error = await Record.ExceptionAsync(() => step.WaitAsync(Bound, ct));
        using var peer = await waiting.WaitAsync(Bound, ct);

        // Assert
        var terminal = Assert.IsType<WorkloadFailureException>(error);
        Assert.Same(cause, Assert.IsAssignableFrom<OperationCanceledException>(terminal.InnerException).InnerException);
        Assert.Equal(1, terminal.Attempts);
    }

    /// <summary>Retry resolves an ambiguous commit from the durable checkpoint.</summary>
    /// <param name="persisted">Whether the commit changed durable state.</param>
    /// <param name="canceled">Whether the commit call surfaces cancellation.</param>
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task ShouldReloadGivenAnUnconfirmedCommitDuringAbandonment(bool persisted, bool canceled)
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var setup = new ProjectorSetup();
        var providerError = new IOException("commit acknowledgement lost");
        setup.Store.BeforeCommit = async (batch, token) =>
        {
            batch.Outcome = ProjectionCommitOutcome.Unconfirmed;

            if (persisted)
                batch.Persist();

            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
            }
            catch (OperationCanceledException) when (!canceled)
            {
                throw providerError;
            }
        };
        await using var provider = await setup.CreateProviderAsync(ct);
        var pass = setup.Pass(provider);

        // Act
        var running = pass.RunAsync(true, ct).AsTask();
        await setup.Store.Committing.Task.WaitAsync(Bound, ct);
        var waiting = setup.Admission.EnterAsync([WorkerAdmission.Projections], false, ct);
        setup.Stall();
        var failed = await running.WaitAsync(Bound, ct);
        (await waiting.WaitAsync(Bound, ct)).Dispose();
        var beforeRetry = setup.Store.Checkpoint;
        setup.Store.BeforeCommit = null;
        var retried = await pass.RunAsync(true, ct);

        // Assert
        Assert.Equal(WorkloadPass.Disposition.Failed, failed.Next);
        var diagnostic = Assert.IsType<ProcessorFailureException>(failed.Failure);
        Assert.Equal(ProcessorFailureStage.Committing, diagnostic.Stage);
        Assert.True(diagnostic.CommitOutcomeUnknown);
        Assert.Equal(ProjectionCheckpoint.Start, diagnostic.Checkpoint);

        if (canceled)
            Assert.IsAssignableFrom<OperationCanceledException>(diagnostic.InnerException);
        else
            Assert.Same(providerError, diagnostic.InnerException);

        Assert.Null(retried.Failure);
        Assert.Equal(persisted ? setup.Store.Checkpoint : ProjectionCheckpoint.Start, beforeRetry);
        Assert.NotEqual(ProjectionCheckpoint.Start, setup.Store.Checkpoint);
        Assert.Equal(1, setup.Store.Commits);
        Assert.Equal(10, setup.Store.Value);
    }

    /// <summary>Scope disposal cannot retain a detached pool reservation after a batch ends.</summary>
    /// <param name="stallDuringBatch">Whether to detach before the batch releases its connection.</param>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ShouldAdmitPeerGivenOnlyScopeCleanupIsBlocked(bool stallDuringBatch)
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var setup = new ProjectorSetup();
        var commit = Signal();
        var disposing = Signal();
        var dispose = Signal();
        setup.Store.BeforeCommit = (_, token) => new ValueTask(commit.Task.WaitAsync(token));
        setup.Scope.End = () =>
        {
            _ = disposing.TrySetResult();
            return new ValueTask(dispose.Task);
        };
        await using var provider = await setup.CreateProviderAsync(ct);
        var pass = setup.Pass(provider);

        // Act
        var running = pass.RunAsync(true, ct).AsTask();
        Task<WorkerAdmission.Permit>? waiting = null;
        var admittedDuringBatch = false;
        Exception? blocked;

        try
        {
            await setup.Store.Committing.Task.WaitAsync(Bound, ct);

            if (stallDuringBatch)
            {
                setup.Stall();
                waiting = setup.Admission.EnterAsync([WorkerAdmission.Projections], false, ct);
                admittedDuringBatch = waiting.IsCompleted;
            }

            commit.SetResult();
            await disposing.Task.WaitAsync(Bound, ct);

            waiting ??= setup.Admission.EnterAsync([WorkerAdmission.Projections], false, ct);

            if (!stallDuringBatch)
                setup.Stall();

            blocked = await Record.ExceptionAsync(() => waiting.WaitAsync(TimeSpan.FromSeconds(1), ct));
        }
        finally
        {
            _ = commit.TrySetResult();
            dispose.SetResult();

            if (waiting is not null)
                (await waiting.WaitAsync(Bound, ct)).Dispose();
        }

        var finished = await running.WaitAsync(Bound, ct);

        // Assert
        Assert.False(admittedDuringBatch);
        Assert.Null(blocked);
        Assert.Null(finished.Failure);
        Assert.Equal(1, setup.Store.Commits);
        Assert.Equal(0, setup.Admission.ObserveWorker().InFlight);
    }

    static readonly TimeSpan Bound = TimeSpan.FromSeconds(5);

    static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    sealed class ProjectorSetup
    {
        internal ManualTestClock Clock { get; } = new();
        internal WorkerAdmission Admission { get; }
        internal BatchStore Store { get; } = new();
        internal ScopeCleanup Scope { get; } = new();

        internal ProjectorSetup()
        {
            Admission = new WorkerAdmission(4, Clock, dependencyCapacities: [
                new WorkerDependencyCapacity(WorkerAdmission.Projections, 1)]);
        }

        internal void Stall()
        {
            Clock.Advance(Admission.StallThreshold);
            Admission.ReleaseStalled();
        }

        internal async Task<ServiceProvider> CreateProviderAsync(CancellationToken ct)
        {
            var events = new InMemoryEventStore();
            var id = Uuid.CreateVersion4();
            await events.AppendAsync(new EventStreamAddress("test", "projectors", id.ToString()), 0,
                [DomainEventSeed.Attach(new ValueChanged(10), id, 1)], ct);
            var services = new ServiceCollection();
            _ = services.AddSingleton<IDomainEventReader>(events);
            _ = services.AddScoped(_ => Scope);
            _ = services.AddScoped<ITestProjectionRepository>(sp =>
            {
                _ = sp.GetRequiredService<ScopeCleanup>();
                return Store;
            });
            _ = services.AddPortia().AddTestProjector<TestProjector>(TestProjector.Name, TestProjector.Source,
                static options => options.FailureAttemptLimit = 1);
            return services.BuildServiceProvider();
        }

        internal WorkloadPass Pass(ServiceProvider provider) => new(provider.GetRequiredService<IServiceScopeFactory>(),
            Admission, provider.GetRequiredService<WorkloadRegistration>(), new WorkloadIdentity(TestProjector.Name),
            null, null, null);

    }

    sealed class ScopeCleanup : IAsyncDisposable
    {
        internal Func<ValueTask>? End { get; set; }

        public ValueTask DisposeAsync() => End?.Invoke() ?? ValueTask.CompletedTask;
    }

    sealed class BatchStore : ITestProjectionRepository
    {
        int _connected;
        internal Func<Batch, CancellationToken, ValueTask>? BeforeCommit { get; set; }
        internal Exception? BatchCleanup { get; set; }
        internal TaskCompletionSource Committing { get; } = Signal();
        internal ProjectionCheckpoint Checkpoint { get; private set; }
        internal int Commits { get; private set; }
        internal int Value { get; private set; }
        public TestProjection Projection { get; private set; } = new();

        public ValueTask<ProjectionCheckpoint> LoadCheckpointAsync(CheckpointIdentity identity, CancellationToken ct) =>
            ValueTask.FromResult(Checkpoint);

        public ValueTask<IProjectionBatch> BeginAsync(ProjectionBatchContext context, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();

            if (Interlocked.Exchange(ref _connected, 1) != 0)
                throw new InvalidOperationException("The connection is still in use.");

            Projection = new TestProjection { Value = Value };
            return ValueTask.FromResult<IProjectionBatch>(new Batch(this));
        }

        internal sealed class Batch(BatchStore store) : IProjectionBatch, IProjectionCommitEvidence
        {
            ProjectionCheckpoint _next;
            internal ProjectionCommitOutcome Outcome { get; set; } = ProjectionCommitOutcome.NotCommitted;
            public ProjectionCommitOutcome CommitOutcome => Outcome;

            internal void Persist()
            {
                store.Checkpoint = _next;
                store.Value = store.Projection.Value;
                store.Commits++;
            }

            public async ValueTask CommitAsync(ProjectionCheckpoint checkpoint, CancellationToken ct)
            {
                _next = checkpoint;
                var committing = store.BeforeCommit?.Invoke(this, ct) ?? ValueTask.CompletedTask;
                _ = store.Committing.TrySetResult();
                await committing;

                Persist();
                Outcome = ProjectionCommitOutcome.Committed;
            }

            public ValueTask DisposeAsync()
            {
                Volatile.Write(ref store._connected, 0);
                return store.BatchCleanup is { } failure ? ValueTask.FromException(failure) : ValueTask.CompletedTask;
            }
        }
    }
}
