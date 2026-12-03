namespace Cntryl.Portia;

/// <summary>Workload failures and source identity survive optional notification transport failures.</summary>
public sealed class WorkloadLifecycleTests
{
    /// <summary>Subscription cleanup cannot replace the exhausted workload failure.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ShouldRetainTerminalFailureGivenSubscriptionDisposal(bool cleanupFails)
    {
        // Arrange
        await using var provider = WorkloadLifecycleTestHost.Create();
        var original = new IOException("workload pass failed");
        var descriptor = new WorkloadLifecycleDescriptor(_ => ValueTask.FromException<ProjectionPassResult>(original));
        var notifier = new WorkloadLifecycleNotifier(cleanupFails);
        using var worker = WorkloadLifecycleTestHost.Worker(provider, descriptor, notifier);
        await worker.StartAsync(TestContext.Current.CancellationToken);

        // Act
        var failure = await Record.ExceptionAsync(() => worker.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken));
        await worker.StopAsync(TestContext.Current.CancellationToken);

        // Assert
        var terminal = Assert.IsType<WorkloadFailureException>(failure);
        Assert.Same(original, terminal.InnerException);

        if (cleanupFails)
            Assert.Same(notifier.CleanupFailure, terminal.Data["Portia.CleanupException"]);
    }

    /// <summary>Source identity stays stable with polling, healthy notifications, or a failed subscription.</summary>
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public async Task ShouldRejectChangedPatternGivenPollingOrNotificationMode(int notificationMode)
    {
        // Arrange
        await using var provider = WorkloadLifecycleTestHost.Create();
        var patterns = new List<string>();
        var reads = 0;
        var current = "first";
        var descriptor = new WorkloadLifecycleDescriptor(_ =>
        {
            patterns.Add(current);
            return current == "first"
                ? ValueTask.FromResult(new ProjectionPassResult(default, true))
                : ValueTask.FromException<ProjectionPassResult>(new IOException("processed second pattern"));
        }, () => EventStreamPattern.ForPattern("audit", current = ++reads <= 2 ? "first" : "second"));
        using var worker = WorkloadLifecycleTestHost.Worker(provider, descriptor,
            notificationMode == 0
                ? null
                : new WorkloadLifecycleNotifier(false, throwOnSubscribe: notificationMode == 2));
        await worker.StartAsync(TestContext.Current.CancellationToken);

        // Act
        var failure = await Record.ExceptionAsync(() => worker.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken));
        await worker.StopAsync(TestContext.Current.CancellationToken);

        // Assert
        var terminal = Assert.IsType<WorkloadFailureException>(failure);
        Assert.Contains("changed its event-stream pattern", terminal.InnerException!.Message, StringComparison.Ordinal);
        Assert.Contains("first", patterns);
        Assert.DoesNotContain("second", patterns);
    }

    /// <summary>A failed notification wait and failed disposal leave healthy work running through polling.</summary>
    [Fact]
    public async Task ShouldContinueProcessingGivenNotificationWaitAndCleanupFail()
    {
        // Arrange
        await using var provider = WorkloadLifecycleTestHost.Create();
        var processedAgain = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var passes = 0;
        var descriptor = new WorkloadLifecycleDescriptor(_ =>
        {
            if (Interlocked.Increment(ref passes) == 2)
                processedAgain.TrySetResult();

            return ValueTask.FromResult(default(ProjectionPassResult));
        });
        var notifier = new RecoveringNotifier();
        using var worker = WorkloadLifecycleTestHost.Worker(provider, descriptor, notifier);
        await worker.StartAsync(TestContext.Current.CancellationToken);
        Exception? processingError;
        bool endedPrematurely;

        // Act
        try
        {
            processingError = await Record.ExceptionAsync(() => processedAgain.Task.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken));
            endedPrematurely = worker.ExecuteTask!.IsCompleted;
        }
        finally
        {
            await worker.StopAsync(TestContext.Current.CancellationToken);
        }

        // Assert
        Assert.Null(processingError);
        Assert.False(endedPrematurely);
        Assert.Equal(1, notifier.FailedDisposals);
        Assert.Equal(2, notifier.Subscriptions);
    }

    /// <summary>Optional notification setup leaves the worker's only permit available for event processing.</summary>
    [Fact]
    public async Task ShouldKeepPassesRunningGivenPendingNotificationAttachment()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var provider = WorkloadLifecycleTestHost.Create();
        var notifier = new PendingNotifier();
        var firstPassed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondPassed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = new WorkloadLifecycleDescriptor(_ =>
        {
            firstPassed.TrySetResult();
            return ValueTask.FromResult(default(ProjectionPassResult));
        }, () => EventStreamPattern.ForPattern("test", "pending"));
        var second = new WorkloadLifecycleDescriptor(_ =>
        {
            secondPassed.TrySetResult();
            return ValueTask.FromResult(default(ProjectionPassResult));
        }, () => EventStreamPattern.ForPattern("test", "healthy"));
        var scopeFactory = provider.GetRequiredService<IServiceScopeFactory>();
        using var worker = new PortiaWorkloadService(scopeFactory,
            [new(first, "first", WorkloadScope.Global, null), new(second, "second", WorkloadScope.Global, null)],
            provider.GetRequiredService<IServiceProviderIsService>(), [new OrderedCoordinator(notifier.Started.Task)],
            notifier: notifier, workerOptions: new PortiaWorkerOptions { MaxConcurrentPasses = 1 });
        await worker.StartAsync(ct);

        // Act
        Exception? stalled;

        try
        {
            stalled = await Record.ExceptionAsync(() =>
                Task.WhenAll(firstPassed.Task, secondPassed.Task).WaitAsync(TimeSpan.FromSeconds(3), ct));
        }
        finally
        {
            notifier.Complete();
            await worker.StopAsync(ct);
        }

        // Assert
        Assert.True(notifier.Started.Task.IsCompletedSuccessfully);
        Assert.Null(stalled);
    }

    /// <summary>Ownership shutdown joins a pending attach and disposes a subscription that arrives during shutdown.</summary>
    [Fact]
    public async Task ShouldDisposeLateNotificationSubscriptionGivenOwnershipStopsDuringAttachment()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var provider = WorkloadLifecycleTestHost.Create();
        var notifier = new PendingNotifier();
        var checkpointStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var checkpoint = new TaskCompletionSource<ProjectionCheckpoint>(TaskCreationOptions.RunContinuationsAsynchronously);
        var passes = 0;
        var descriptor = new WorkloadLifecycleDescriptor(_ =>
        {
            Interlocked.Increment(ref passes);
            return ValueTask.FromResult(default(ProjectionPassResult));
        }, () => EventStreamPattern.ForPattern("test", "pending"), loadCheckpoint: _ =>
        {
            checkpointStarted.SetResult();
            // A provider may return progress after revocation. The pass checks again before invoking a handler.
            return new ValueTask<ProjectionCheckpoint>(checkpoint.Task);
        });
        using var worker = WorkloadLifecycleTestHost.Worker(provider, descriptor, notifier);
        await worker.StartAsync(ct);
        await checkpointStarted.Task.WaitAsync(TimeSpan.FromSeconds(3), ct);

        // Act
        var stop = worker.StopAsync(ct);
        bool stoppedBeforeAttachment;

        try
        {
            await notifier.Canceled.Task.WaitAsync(TimeSpan.FromSeconds(3), ct);
            checkpoint.SetResult(ProjectionCheckpoint.Start);
            stoppedBeforeAttachment = stop.IsCompleted;
        }
        finally
        {
            _ = checkpoint.TrySetResult(ProjectionCheckpoint.Start);
            notifier.Complete();
            await stop.WaitAsync(TimeSpan.FromSeconds(3), ct);
        }

        // Assert
        Assert.False(stoppedBeforeAttachment);
        Assert.Equal(1, notifier.Disposals);
        Assert.Equal(0, Volatile.Read(ref passes));
    }

    /// <summary>A failing notification attachment during revocation does not fail the processor.</summary>
    [Fact]
    public async Task ShouldStopCleanlyGivenNotificationAttachmentFailsDuringRevocation()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var provider = WorkloadLifecycleTestHost.Create();
        var notifier = new RevokingNotifier();
        var passes = 0;
        var descriptor = new WorkloadLifecycleDescriptor(_ =>
        {
            Interlocked.Increment(ref passes);
            return ValueTask.FromResult(default(ProjectionPassResult));
        });
        using var worker = WorkloadLifecycleTestHost.Worker(provider, descriptor, notifier, notifier);
        await worker.StartAsync(ct);

        // Act
        var failure = await Record.ExceptionAsync(() => notifier.Ownership.Task.Unwrap().WaitAsync(TimeSpan.FromSeconds(3), ct));
        await worker.StopAsync(ct);

        // Assert
        Assert.Null(failure);
        Assert.Equal(0, Volatile.Read(ref passes));
    }

    sealed class RevokingNotifier : IWorkloadCoordinator, IDomainEventNotifier
    {
        Action? _revoke;

        internal TaskCompletionSource<Task> Ownership { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task RunAsync(
            Func<IReadOnlyCollection<WorkloadIdentity>> workloads,
            Func<WorkloadIdentity, CancellationToken, Task> run,
            CancellationToken ct = default
        )
        {
            using var ownership = CancellationTokenSource.CreateLinkedTokenSource(ct);
            _revoke = ownership.Cancel;
            var callback = run(workloads().Single(), ownership.Token);
            _ = Ownership.TrySetResult(callback);
            await callback;
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
        }

        public ValueTask<IDomainEventSubscription> SubscribeAsync(EventStreamPattern pattern, CancellationToken ct = default)
        {
            _revoke!();
            return ValueTask.FromException<IDomainEventSubscription>(new IOException("notification attachment failed"));
        }
    }

    sealed class OrderedCoordinator(Task firstAttaching) : IWorkloadCoordinator
    {
        public async Task RunAsync(
            Func<IReadOnlyCollection<WorkloadIdentity>> workloads,
            Func<WorkloadIdentity, CancellationToken, Task> run,
            CancellationToken ct = default
        )
        {
            var owned = workloads();
            var first = run(owned.Single(identity => identity.Name == "first"), ct);
            await firstAttaching.WaitAsync(ct);
            await Task.WhenAll(first, run(owned.Single(identity => identity.Name == "second"), ct));
        }
    }

    sealed class PendingNotifier : IDomainEventNotifier
    {
        readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Canceled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int Disposals { get; private set; }

        internal void Complete() => _ = _release.TrySetResult();

        public async ValueTask<IDomainEventSubscription> SubscribeAsync(EventStreamPattern pattern, CancellationToken ct = default)
        {
            if (pattern.Area != "pending")
                return new Subscription(null);

            using var registration = ct.Register(() => _ = Canceled.TrySetResult());
            _ = Started.TrySetResult();
            await _release.Task;
            return new Subscription(this);
        }

        sealed class Subscription(PendingNotifier? owner) : IDomainEventSubscription
        {
            public ValueTask WaitAsync(CancellationToken ct = default) => new(Task.Delay(Timeout.InfiniteTimeSpan, ct));

            public ValueTask DisposeAsync()
            {
                if (owner is not null)
                    owner.Disposals++;

                return ValueTask.CompletedTask;
            }
        }
    }

    sealed class RecoveringNotifier : IDomainEventNotifier
    {
        internal int Subscriptions { get; private set; }
        internal int FailedDisposals { get; private set; }

        public ValueTask<IDomainEventSubscription> SubscribeAsync(
            EventStreamPattern pattern,
            CancellationToken ct = default
        )
            => ValueTask.FromResult<IDomainEventSubscription>(++Subscriptions == 1
                ? new FailedSubscription(this)
                : new HealthySubscription());

        sealed class FailedSubscription(RecoveringNotifier owner) : IDomainEventSubscription
        {
            public ValueTask WaitAsync(CancellationToken ct = default)
                => ValueTask.FromException(new IOException("notification wait failed"));

            public ValueTask DisposeAsync()
            {
                owner.FailedDisposals++;
                return ValueTask.FromException(new IOException("notification disposal failed"));
            }
        }

        sealed class HealthySubscription : IDomainEventSubscription
        {
            public ValueTask WaitAsync(CancellationToken ct = default) => new(Task.Delay(Timeout.InfiniteTimeSpan, ct));
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }
}
