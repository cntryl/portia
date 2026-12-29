namespace Cntryl.Portia;

/// <summary>Attaching to event notifications while a workload runs.</summary>
public sealed class WorkloadNotificationsTests
{
    static readonly TimeSpan Bound = TimeSpan.FromSeconds(3);

    /// <summary>A refused subscription is tried again after its delay, whatever happens to the wall clock.</summary>
    [Fact]
    public async Task ShouldSubscribeAgainGivenClockSetBackAfterRefusal()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var clock = new ManualTestClock();
        var notifier = new RefusingNotifier();
        var registration = new WorkloadRegistration(
            new WorkloadLifecycleDescriptor(static _ => ValueTask.FromResult(default(ProjectionPassResult))),
            "notified", WorkloadScope.Global, options =>
            {
                options.PollInterval = TimeSpan.FromSeconds(1);
                options.MaximumFailureDelay = TimeSpan.FromSeconds(5);
            });
        var notifications = new WorkloadNotifications(notifier, registration, clock, null, ct);
        var pattern = EventStreamPattern.ForPattern("test", "notified");
        await notifications.RefreshAsync(pattern);
        await notifications.RefreshAsync(pattern);
        var refused = notifier.Attempts;

        // Act
        clock.SetBack(TimeSpan.FromHours(1));
        clock.Advance(TimeSpan.FromSeconds(5));
        await notifications.RefreshAsync(pattern);

        // Assert
        Assert.Equal(1, refused);
        Assert.Equal(2, notifier.Attempts);
    }

    /// <summary>A fatal subscription failure does not enter the notification retry loop.</summary>
    [Fact]
    public async Task ShouldPropagateFatalFailureGivenNotificationAttachmentFails()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var fatal = new InsufficientExecutionStackException("synthetic notification attach failure");
        var descriptor = new WorkloadLifecycleDescriptor(static _ => default);
        var registration = new WorkloadRegistration(descriptor, "notified", WorkloadScope.Global, null);
        var notifier = new RefusingNotifier(fatal);
        var notifications = new WorkloadNotifications(notifier, registration, TimeProvider.System, null, ct);
        var pattern = EventStreamPattern.ForPattern("test", "notified");

        // Act
        var failure = await Record.ExceptionAsync(() => notifications.RefreshAsync(pattern).AsTask());

        // Assert
        Assert.Same(fatal, failure);
        Assert.Equal(1, notifier.Attempts);
    }

    /// <summary>A fatal initial watch failure gives up its admission wait or granted permit.</summary>
    /// <param name="waitForCancellation">Whether the watch fails only after admission stops it.</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ShouldReleasePermitGivenFatalNotificationWatchFailureOnAdmission(bool waitForCancellation)
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
        await using var provider = WorkloadLifecycleTestHost.Create();
        var fatal = new InsufficientExecutionStackException("synthetic notification watch failure");
        var notifier = new FatalWaitNotifier(fatal, waitForCancellation);
        var pattern = EventStreamPattern.ForPattern("test", "notified");
        var descriptor = new WorkloadLifecycleDescriptor(static _ => default, () => pattern) { DeclaredPattern = pattern };
        var registration = new WorkloadRegistration(descriptor, "notified", WorkloadScope.Global, null);
        var gate = new WorkerAdmission(1, TimeProvider.System);
        var notifications = new WorkloadNotifications(notifier, registration, TimeProvider.System, null, ct);
        var pass = new WorkloadPass(provider.GetRequiredService<IServiceScopeFactory>(), gate, registration,
            new WorkloadIdentity("notified"), notifications, null, null);
        using var held = await gate.EnterAsync(registration.Dependencies, true, ct);
        var running = pass.RunAsync(false, lifetime.Token).AsTask();
        await notifier.Waiting.Task.WaitAsync(Bound, ct);

        // Act
        if (waitForCancellation)
            held.Dispose();

        var failure = await Record.ExceptionAsync(() => running.WaitAsync(Bound, ct));
        var afterFailure = gate.ObserveWorker();
        await lifetime.CancelAsync();
        _ = await Record.ExceptionAsync(() => running.WaitAsync(Bound, ct));
        held.Dispose();
        await notifications.StopAsync(failure);

        // Assert
        Assert.Same(fatal, failure);
        Assert.Equal(0, afterFailure.Queued);
        Assert.Equal(waitForCancellation ? 0 : 1, afterFailure.InFlight);
        Assert.Equal(0, gate.ObserveWorker().InFlight);
        Assert.Null(descriptor.LastPassOptions);
        Assert.True(notifier.Disposed);
    }

    /// <summary>A fatal source wait terminates a worker using single-workload coordination.</summary>
    [Fact]
    public async Task ShouldStopWorkerGivenFatalNotificationWaitFailure()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var provider = WorkloadLifecycleTestHost.Create();
        var fatal = new InsufficientExecutionStackException("synthetic notification wait failure");
        var notifier = new FatalWaitNotifier(fatal, waitForCancellation: false);
        var descriptor = new WorkloadLifecycleDescriptor(static _ => default);
        using var worker = WorkloadLifecycleTestHost.Worker(provider, descriptor, notifier);
        await worker.StartAsync(ct);
        await notifier.Waiting.Task.WaitAsync(Bound, ct);

        // Act
        var failure = await Record.ExceptionAsync(() => worker.ExecuteTask!.WaitAsync(Bound, ct));
        await worker.StopAsync(ct);

        // Assert
        Assert.Same(fatal, failure);
        Assert.True(notifier.Disposed);
    }

    sealed class RefusingNotifier(Exception? failure = null) : IDomainEventNotifier
    {
        internal int Attempts { get; private set; }

        public ValueTask<IDomainEventSubscription> SubscribeAsync(EventStreamPattern pattern, CancellationToken ct = default)
        {
            Attempts++;
            return ValueTask.FromException<IDomainEventSubscription>(failure ?? new IOException("notifications unavailable"));
        }
    }

    sealed class FatalWaitNotifier(Exception failure, bool waitForCancellation) : IDomainEventNotifier, IDomainEventSubscription
    {
        internal TaskCompletionSource Waiting { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal bool Disposed { get; private set; }

        public ValueTask<IDomainEventSubscription> SubscribeAsync(EventStreamPattern pattern, CancellationToken ct = default)
            => ValueTask.FromResult<IDomainEventSubscription>(this);

        public async ValueTask WaitAsync(CancellationToken ct = default)
        {
            Waiting.TrySetResult();

            if (waitForCancellation)
            {
                try
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                }
            }

            throw failure;
        }

        public ValueTask DisposeAsync()
        {
            Disposed = true;
            return ValueTask.CompletedTask;
        }
    }
}
