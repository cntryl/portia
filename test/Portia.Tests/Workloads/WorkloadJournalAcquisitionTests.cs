namespace Cntryl.Portia;

/// <summary>
///     The operational journal is acquired when a workload has work or needs operator attention, not for every
///     owned workload at startup, so an idle fleet makes no durable journal writes.
/// </summary>
public sealed class WorkloadJournalAcquisitionTests
{
    static readonly EventStreamPattern Source = EventStreamPattern.ForPattern("test", "projectors");
    static readonly OperationalTarget FirstTarget = new("first", Source.ToString(), OperationalScope.Global);
    static readonly TimeSpan JournalRetryDelay = TimeSpan.FromSeconds(5);

    /// <summary>An uncertain ownership write returns to dispatch and is confirmed by the same session.</summary>
    [Fact]
    public async Task ShouldYieldAfterLostOwnershipAcknowledgmentGivenOneDispatchSlot()
    {
        // Arrange
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var ct = lifetime.Token;
        var clock = new ManualTestClock();
        var first = new ScopedDescriptor();
        var peer = new ScopedDescriptor();
        var journal = new CountingJournal
        {
            AfterExchange = static _ => throw new IOException("ownership acknowledgment lost")
        };
        await using var provider = await ScopedHostAsync(journal, ct);
        var admission = new WorkerAdmission(1, clock);
        var options = new OperationalOptions { JournalRetryDelay = JournalRetryDelay };
        var waits = new List<OperationalJournalWait?>();
        var firstTransition = CreateTransition("first", first, journal);
        var peerTransition = CreateTransition("peer", peer, null);
        var probe = await firstTransition.StepAsync(false, ct);

        // Act
        var acquisition = firstTransition.StepAsync(probe.Woken, ct);
        var yielded = acquisition.IsCompleted;

        if (!yielded)
            await lifetime.CancelAsync();

        var retry = await acquisition;
        var peerResult = await peerTransition.StepAsync(false, ct);
        clock.Advance(retry.Delay);
        var resumed = await firstTransition.StepAsync(retry.Woken, ct);
        var owned = await journal.ReadAsync(FirstTarget, TestContext.Current.CancellationToken);

        // Assert
        Assert.True(yielded);
        Assert.Equal(WorkloadPassTransition.Action.Delay, retry.Next);
        Assert.InRange(retry.Delay, JournalRetryDelay / 2, JournalRetryDelay);
        Assert.Equal(WorkloadPassTransition.Action.WaitForEvents, peerResult.Next);
        Assert.Equal(WorkloadPassTransition.Action.Continue, resumed.Next);
        Assert.Equal(1, journal.Exchanges);
        Assert.Equal(1, owned?.Revision);
        Assert.Collection(waits, wait => Assert.Equal(1, wait?.Failures), Assert.Null);
        Assert.Equal(0, admission.ObserveWorker().InFlight);

        WorkloadPassTransition CreateTransition(string name, ScopedDescriptor descriptor, IOperationalStore? store)
        {
            var registration = new WorkloadRegistration(descriptor, name, WorkloadScope.Global, null);
            var identity = new WorkloadIdentity(name);
            var pass = new WorkloadPass(provider.GetRequiredService<IServiceScopeFactory>(), admission, registration,
                identity, store, null, null, null);
            return new WorkloadPassTransition(pass, registration, identity, clock, null, null,
                () => new OperationalSession(journal, options, new EmptyApplicationTopology(), clock, waits.Add));
        }
    }

    /// <summary>Ownership retries fit inside the broker's idle transaction lock window.</summary>
    [Fact]
    public void ShouldBoundOwnershipRetryDelayToBrokerIdleLockWindowGivenRepeatedFailures()
    {
        // Arrange
        var initialDelay = TimeSpan.FromSeconds(30);
        const int failures = 100;

        // Act
        var delay = OperationalSession.OwnershipRetryDelay(initialDelay, failures);

        // Assert
        Assert.InRange(delay, TimeSpan.FromSeconds(2.5), TimeSpan.FromSeconds(5));
    }

    /// <summary>A live workload lock reports overdue at the stop deadline and logs one escalation.</summary>
    [Fact]
    public async Task ShouldReportAnOverdueHandoffOnceGivenRepeatedWorkloadLocks()
    {
        // Arrange
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        var ct = deadline.Token;
        var clock = new ManualTestClock();
        var identity = new WorkloadIdentity("first");
        var first = new ScopedDescriptor();
        var registry = new ProcessorRuntimeStatusRegistry();
        var logger = new CapturingLogger<PortiaWorkloadService>();
        var journal = new CountingJournal
        {
            BeforeExchange = static (_, _) => ValueTask.FromException(
                new OperationalJournalWorkloadLockException("previous session still has a lock",
                    new IOException("synthetic workload lock")))
        };
        await using var provider = await ScopedHostAsync(journal, ct);
        using var worker = ScopedWorker(provider, journal, clock, new WorkloadLifecycleCoordinator(),
            first, status: registry, logger: logger);
        await worker.StartAsync(ct);
        await WaitForJournalDelayAsync();

        // Act
        ProcessorExecutionStatus? before;
        ProcessorExecutionStatus? overdue;

        try
        {
            before = registry.Observe(identity);
            clock.Advance(TimeSpan.FromSeconds(31));
            overdue = registry.Observe(identity);
            await WaitForJournalDelayAsync();
            clock.Advance(TimeSpan.FromSeconds(31));
            await WaitForJournalDelayAsync();
        }
        finally
        {
            await worker.StopAsync(ct);
        }

        // Assert
        Assert.Equal("waiting_for_journal", before?.Phase);
        Assert.Equal("waiting_for_handoff", overdue?.Phase);
        Assert.True(overdue?.Handoff?.IsOverdue);
        Assert.Equal("workload-lock-conflict", overdue?.Reason);
        Assert.Single(logger.Events, item => item.EventId == 2007);
        Assert.Equal(3, journal.Exchanges);
        Assert.Null(registry.Observe(identity));

        async Task WaitForJournalDelayAsync()
        {
            while (await clock.WaitForDelayAsync(ct) < TimeSpan.FromSeconds(2))
            {
                // The workstation pressure sampler can also register a timer with this clock.
            }
        }
    }

    /// <summary>An acquisition attempt uses the only permit during I/O and yields it while retrying.</summary>
    [Fact]
    public async Task ShouldReleaseScopeAndPermitGivenAcquisitionBackoff()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var clock = new ManualTestClock();
        var acquisitionEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finishAcquisition = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = new ScopedDescriptor();
        var peer = new ScopedDescriptor();
        var probeDisposedAtAcquisition = false;
        var journal = new CountingJournal
        {
            BeforeExchange = async (state, token) =>
            {
                if (state.Target.Processor != "first")
                    return;

                probeDisposedAtAcquisition = first.ProbeScope?.Disposed == true;
                acquisitionEntered.SetResult();
                await finishAcquisition.Task.WaitAsync(token);
                throw new IOException("journal unavailable");
            }
        };
        var coordinator = new PeerCoordinator(acquisitionEntered.Task);
        await using var provider = await ScopedHostAsync(journal, ct);
        using var worker = ScopedWorker(provider, journal, clock, coordinator, first, peer);

        // Act
        await worker.StartAsync(ct);
        bool peerStartedDuringAcquisition;
        bool probeDisposedDuringBackoff;
        bool firstRanDuringBackoff;
        TimeSpan delay;

        try
        {
            await coordinator.PeerInvoked.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
            peerStartedDuringAcquisition = peer.ProbeScope is not null;
            finishAcquisition.SetResult();
            do
            {
                delay = await clock.WaitForDelayAsync(ct);
            } while (delay == TimeSpan.FromMinutes(1));
            await peer.Ran.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
            probeDisposedDuringBackoff = first.ProbeScope?.Disposed == true;
            firstRanDuringBackoff = first.Ran.Task.IsCompleted;
        }
        finally
        {
            await worker.StopAsync(ct);
        }

        // Assert
        Assert.False(peerStartedDuringAcquisition);
        Assert.True(probeDisposedAtAcquisition);
        Assert.InRange(delay, TimeSpan.FromTicks(JournalRetryDelay.Ticks / 2), JournalRetryDelay);
        Assert.True(probeDisposedDuringBackoff);
        Assert.False(firstRanDuringBackoff);
    }

    /// <summary>The acquisition request survives native progress advancing past the probe's events.</summary>
    [Fact]
    public async Task ShouldUseFreshScopeAndNativeProgressGivenAcquisitionRetries()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var clock = new ManualTestClock();
        var first = new ScopedDescriptor();
        var failed = false;
        var journal = new CountingJournal
        {
            BeforeExchange = (_, _) =>
            {
                if (failed)
                    return ValueTask.CompletedTask;

                failed = true;
                return ValueTask.FromException(new IOException("journal unavailable"));
            }
        };
        await using var provider = await ScopedHostAsync(journal, ct);
        var native = new ProjectionCheckpoint(
            await provider.GetRequiredService<IDomainEventReader>().GetTailCursorAsync(Source, ct));
        using var worker = ScopedWorker(provider, journal, clock, new WorkloadLifecycleCoordinator(), first);
        await worker.StartAsync(ct);

        // Act
        (PassScope Scope, ProjectionCheckpoint Checkpoint, OperationalSession? Session) run;

        try
        {
            var delay = await clock.WaitForDelayAsync(ct);
            first.NativeCheckpoint = native;
            clock.Advance(delay);
            run = await first.Ran.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
            // Stop only after the pass has released its scope and scheduled the next poll.
            _ = await clock.WaitForDelayAsync(ct);
        }
        finally
        {
            await worker.StopAsync(ct);
        }

        // Assert
        Assert.True(first.ProbeScope?.Disposed);
        Assert.NotSame(first.ProbeScope, run.Scope);
        Assert.True(run.Scope.Disposed);
        Assert.Equal(native, run.Checkpoint);
        Assert.Equal(native.Cursor.Value, run.Session!.State.Checkpoint);
    }

    /// <summary>Revocation cancels the acquisition backoff and ends the ownership without a fresh pass.</summary>
    [Fact]
    public async Task ShouldStopAcquiringGivenRevocationDuringBackoff()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var clock = new ManualTestClock();
        var first = new ScopedDescriptor();
        var journal = new CountingJournal
        {
            BeforeExchange = (_, _) => ValueTask.FromException(new IOException("journal unavailable"))
        };
        await using var provider = await ScopedHostAsync(journal, ct);
        using var worker = ScopedWorker(provider, journal, clock, new WorkloadLifecycleCoordinator(), first);
        await worker.StartAsync(ct);
        var delay = await clock.WaitForDelayAsync(ct);

        // Act
        await worker.StopAsync(ct);
        clock.Advance(delay);

        // Assert
        Assert.InRange(delay, TimeSpan.FromTicks(JournalRetryDelay.Ticks / 2), JournalRetryDelay);
        Assert.True(first.ProbeScope?.Disposed);
        Assert.Equal(1, journal.Exchanges);
        Assert.False(first.Ran.Task.IsCompleted);
    }

    /// <summary>A fatal journal failure faults its owned workload without retrying or invoking the handler.</summary>
    [Fact]
    public async Task ShouldStopWorkloadGivenFatalJournalAcquisitionFailure()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var fatal = new SyntheticOutOfMemoryException("synthetic fatal journal failure");
        var first = new ScopedDescriptor();
        var journal = new CountingJournal
        {
            BeforeExchange = (_, _) => ValueTask.FromException(fatal)
        };
        await using var provider = await ScopedHostAsync(journal, ct);
        using var worker = ScopedWorker(provider, journal, new ManualTestClock(), new WorkloadLifecycleCoordinator(), first);

        // Act
        await worker.StartAsync(ct);
        var error = await Record.ExceptionAsync(() => worker.ExecuteTask!
            .WaitAsync(TimeSpan.FromSeconds(3), ct));
        await worker.StopAsync(ct);

        // Assert
        var failure = Assert.IsType<WorkloadFailureException>(error);
        Assert.Same(fatal, failure.InnerException);
        Assert.Equal(1, journal.Exchanges);
        Assert.False(first.Ran.Task.IsCompleted);
    }

    /// <summary>A journal read that ignores cancellation cannot grant permission to write after revocation.</summary>
    [Fact]
    public async Task ShouldSkipOwnershipWriteGivenRevocationDuringJournalRead()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var reading = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var finishRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reads = 0;
        var first = new ScopedDescriptor();
        var journal = new CountingJournal
        {
            BeforeRead = async (_, token) =>
            {
                if (++reads == 2)
                {
                    reading.SetResult(token);
                    await finishRead.Task;
                }
            }
        };
        await using var provider = await ScopedHostAsync(journal, ct);
        using var worker = ScopedWorker(provider, journal, new ManualTestClock(), new WorkloadLifecycleCoordinator(), first);
        await worker.StartAsync(ct);
        var ownership = await reading.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);

        // Act
        var stopping = worker.StopAsync(ct);
        var revoked = ownership.IsCancellationRequested;
        finishRead.SetResult();
        await stopping;

        // Assert
        Assert.True(revoked);
        Assert.True(first.ProbeScope?.Disposed);
        Assert.Equal(0, journal.Exchanges);
        Assert.Null(await journal.Inner.ReadAsync(FirstTarget, ct));
        Assert.False(first.Ran.Task.IsCompleted);
    }

    /// <summary>A lost response adopts the same ownership row and its original recovery sources.</summary>
    /// <param name="retryInSession">Whether the provider error uses journal backoff or the workload's retry policy.</param>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ShouldAdoptPersistedOwnershipGivenLostAcquisitionAcknowledgement(bool retryInSession)
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var clock = new ManualTestClock();
        var first = new ScopedDescriptor();
        var acknowledgements = 0;
        var journal = new CountingJournal
        {
            AfterExchange = _ =>
            {
                if (++acknowledgements == 1)
                {
                    throw retryInSession
                        ? new IOException("ownership acknowledgement lost")
                        : new InvalidOperationException("ownership acknowledgement lost");
                }
            }
        };
        await using var provider = await ScopedHostAsync(journal, ct);
        var previousOwner = new OperationalSession(journal.Inner, new OperationalOptions(),
            new EmptyApplicationTopology(), clock);
        var settings = new OperationalProcessingSettings(1, 1, 1, TimeSpan.TicksPerSecond, TimeSpan.TicksPerSecond);
        await previousOwner.AcquireAsync(FirstTarget, ProcessorKinds.Projector, settings, null, ct);
        var events = provider.GetRequiredService<IDomainEventReader>();
        List<DomainEventRecord> records = [];

        await foreach (var record in events.ReadAsync(Source, ct: ct))
            records.Add(record);

        _ = await previousOwner.BeginAsync(records, ProjectionCheckpoint.Start, ct);
        using var worker = ScopedWorker(provider, journal, clock, new WorkloadLifecycleCoordinator(), first);
        await worker.StartAsync(ct);
        var delay = await clock.WaitForDelayAsync(ct);
        var acquired = await journal.Inner.ReadAsync(FirstTarget, ct);

        // Act
        (PassScope Scope, ProjectionCheckpoint Checkpoint, OperationalSession? Session) run;

        try
        {
            clock.Advance(delay);
            run = await first.Ran.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
            _ = await clock.WaitForDelayAsync(ct);
        }
        finally
        {
            await worker.StopAsync(ct);
        }

        // Assert

        if (retryInSession)
        {
            Assert.InRange(delay, TimeSpan.FromTicks(JournalRetryDelay.Ticks / 2), JournalRetryDelay);
        }
        else
        {
            Assert.Equal(TimeSpan.FromSeconds(1), delay);
        }

        Assert.Equal(1, journal.Exchanges);
        Assert.NotNull(acquired);
        Assert.NotEqual(previousOwner.State.OwnerSession, acquired.OwnerSession);
        Assert.Equal(acquired.OwnerSession, run.Session!.State.OwnerSession);
        Assert.Equal(acquired.Revision, run.Session.State.Revision);
        Assert.Equal(records.Select(OperationalSource.From), run.Session.InterruptedSources);
        Assert.Equal(OperationalAttemptOutcomes.Interrupted, Assert.Single(acquired.Attempts).Outcome);
    }

    /// <summary>Admission stays occupied until the pass scope finishes disposing.</summary>
    [Fact]
    public async Task ShouldFinishProbeDisposalGivenPeerWaitingForPermit()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var disposing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finishDisposal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = new ScopedDescriptor
        {
            DisposeProbe = async () =>
            {
                disposing.SetResult();
                await finishDisposal.Task.WaitAsync(ct);
            }
        };
        var peer = new ScopedDescriptor();
        var journal = new CountingJournal();
        var coordinator = new PeerCoordinator(disposing.Task);
        await using var provider = await ScopedHostAsync(journal, ct);
        using var worker = ScopedWorker(provider, journal, new ManualTestClock(), coordinator, first, peer);
        await worker.StartAsync(ct);

        // Act
        bool peerEnteredDuringDisposal;
        int exchangesDuringDisposal;

        try
        {
            await coordinator.PeerInvoked.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
            peerEnteredDuringDisposal = peer.ProbeScope is not null;
            exchangesDuringDisposal = journal.Exchanges;
            finishDisposal.SetResult();
            _ = await first.Ran.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
            _ = await peer.Ran.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
        }
        finally
        {
            _ = finishDisposal.TrySetResult();
            await worker.StopAsync(ct);
        }

        // Assert
        Assert.False(peerEnteredDuringDisposal);
        Assert.Equal(0, exchangesDuringDisposal);
        Assert.True(first.ProbeScope?.Disposed);
    }

    /// <summary>Scope cleanup preserves the original processing exception.</summary>
    [Fact]
    public async Task ShouldRetainPrimaryFailureGivenScopeDisposalFails()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var processing = new IOException("processing failed");
        var cleanup = new IOException("scope disposal failed");
        var first = new ScopedDescriptor
        {
            Run = () => throw processing,
            DisposePass = () => ValueTask.FromException(cleanup)
        };
        await using var provider = await ScopedHostAsync(new CountingJournal(), ct);
        using var worker = ScopedWorker(provider, null, new ManualTestClock(), new WorkloadLifecycleCoordinator(), first);
        await worker.StartAsync(ct);

        // Act
        var failure = await Record.ExceptionAsync(() => worker.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(5), ct));

        // Assert
        var terminal = Assert.IsType<WorkloadFailureException>(failure);
        Assert.Same(processing, terminal.InnerException);
        Assert.Same(cleanup, processing.Data["Portia.CleanupException"]);
    }

    /// <summary>Scope disposal after the pass returns confirmed progress records that progress on failure.</summary>
    [Fact]
    public async Task ShouldRecordConfirmedProgressGivenCompletedPassAndScopeDisposalFailure()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var clock = new ManualTestClock();
        var journal = new CountingJournal();
        await using var provider = await ScopedHostAsync(journal, ct);
        var native = new ProjectionCheckpoint(
            await provider.GetRequiredService<IDomainEventReader>().GetTailCursorAsync(Source, ct));
        var first = new ScopedDescriptor
        {
            Run = () => new ProjectionPassResult(native, false),
            DisposePass = () => ValueTask.FromException(new IOException("scope disposal failed"))
        };
        using var worker = ScopedWorker(provider, journal, clock, new WorkloadLifecycleCoordinator(), first);

        // Act
        await worker.StartAsync(ct);

        try
        {
            _ = await clock.WaitForDelayAsync(ct);
        }
        finally
        {
            await worker.StopAsync(ct);
        }

        // Assert
        var state = await journal.Inner.ReadAsync(FirstTarget, ct);
        Assert.NotNull(state);
        var attempt = Assert.Single(state.Attempts);
        Assert.Equal(OperationalAttemptOutcomes.CommittedCleanupFailed, attempt.Outcome);
        Assert.Equal(nameof(ProcessorFailureStage.Disposing), attempt.FailureStage);
        Assert.Equal(native.Cursor.Value, attempt.NextCheckpoint);
        Assert.Equal(native.Cursor.Value, state.Checkpoint);
    }

    /// <summary>A healthy workload with nothing to read leaves the journal untouched.</summary>
    [Fact]
    public async Task ShouldNotAcquireJournalGivenHealthyWorkloadWithoutEvents()
    {
        // Arrange
        var journal = new CountingJournal();
        await using var host = Host(journal, new InMemoryEventStore(), out var target, out var worker);

        // Act
        await worker.StartAsync(TestContext.Current.CancellationToken);
        await WaitUntilAsync(() => target.CheckpointLoads >= 1);
        await Task.Delay(100, TestContext.Current.CancellationToken);
        await worker.StopAsync(TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(0, journal.Exchanges);
    }

    /// <summary>Events to process acquire the journal before the first batch, and the batch commits.</summary>
    [Fact]
    public async Task ShouldAcquireJournalBeforeProcessingGivenEvents()
    {
        // Arrange
        var journal = new CountingJournal();
        var events = new InMemoryEventStore();
        var id = Uuid.CreateVersion4();
        await events.AppendAsync(new EventStreamAddress("test", "projectors", id.ToString()), 0,
            [DomainEventSeed.Attach(new ValueChanged(42), id, 1)], TestContext.Current.CancellationToken);
        await using var host = Host(journal, events, out var target, out var worker);

        // Act
        await worker.StartAsync(TestContext.Current.CancellationToken);
        await WaitUntilAsync(() => target.Projection.Value == 42);
        await worker.StopAsync(TestContext.Current.CancellationToken);

        // Assert
        Assert.True(journal.Exchanges >= 1);
        Assert.True(journal.FirstExchangeBeforeCommit);
    }

    /// <summary>A workload the journal shows as failing is acquired at once, so repair binds to the live owner.</summary>
    [Fact]
    public async Task ShouldAcquireJournalEagerlyGivenRecordedFailures()
    {
        // Arrange
        var journal = new CountingJournal();
        var target = new OperationalTarget("test-projector", Source.ToString(), new OperationalScope(null));
        _ = await journal.CompareExchangeAsync(new OperationalProcessorState(target, ProcessorKinds.Projector,
            Guid.NewGuid(), 1, null, new OperationalProcessingSettings(1, 1, 1, 1, 1), [], null, [], [], [], 1,
            DateTimeOffset.UtcNow), 0, Guid.Empty, TestContext.Current.CancellationToken);
        var seeded = journal.Exchanges;
        await using var host = Host(journal, new InMemoryEventStore(), out _, out var worker);

        // Act
        await worker.StartAsync(TestContext.Current.CancellationToken);
        await WaitUntilAsync(() => journal.Exchanges > seeded);
        await worker.StopAsync(TestContext.Current.CancellationToken);

        // Assert
        Assert.True(journal.Exchanges > seeded);
    }

    static ServiceProvider Host(
        CountingJournal journal,
        InMemoryEventStore events,
        out RecordingProjectionTarget target,
        out PortiaWorkloadService worker
    )
    {
        target = new RecordingProjectionTarget();
        var services = new ServiceCollection();
        _ = services.AddSingleton<IDomainEventReader>(events);
        var repository = target;
        _ = services.AddScoped<ITestProjectionRepository>(_ => repository);
        _ = services.AddSingleton<IOperationalStore>(journal);
        _ = services.AddSingleton<IProjectionCheckpointStore>(journal.Inner);
        _ = services.AddSingleton<IOperationalReactionCheckpointStore>(journal.Inner);
        _ = services.AddSingleton(new OperationalOptions { JournalRetryDelay = TimeSpan.FromMilliseconds(1) });
        _ = services.AddSingleton<IApplicationTopology, EmptyApplicationTopology>();
        _ = services.AddScoped<OperationalExecution>();
        _ = services.AddPortia().AddTestProjector<TestProjector>("test-projector", TestProjector.Source,
            options => options.PollInterval = TimeSpan.FromMilliseconds(10));
        var provider = services.BuildServiceProvider();
        worker = new PortiaWorkloadService(provider.GetRequiredService<IServiceScopeFactory>(),
            provider.GetServices<WorkloadRegistration>(), provider.GetRequiredService<IServiceProviderIsService>(),
            [new WorkloadLifecycleCoordinator()], operationalStore: journal,
            operationalOptions: provider.GetRequiredService<OperationalOptions>(),
            topology: provider.GetRequiredService<IApplicationTopology>());
        journal.Target = target;
        return provider;
    }

    static async Task WaitUntilAsync(Func<bool> condition)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        while (!condition())
            await Task.Delay(10, deadline.Token);
    }

    static async Task<ServiceProvider> ScopedHostAsync(CountingJournal journal, CancellationToken ct)
    {
        var events = new InMemoryEventStore();
        var id = Uuid.CreateVersion4();
        await events.AppendAsync(new EventStreamAddress("test", "projectors", id.ToString()), 0,
            [DomainEventSeed.Attach(new ValueChanged(42), id, 1)], ct);
        var services = new ServiceCollection();
        _ = services.AddPortia();
        _ = services.AddSingleton<IDomainEventReader>(events);
        _ = services.AddSingleton<IProjectionCheckpointStore>(journal.Inner);
        _ = services.AddSingleton<IOperationalReactionCheckpointStore>(journal.Inner);
        _ = services.AddScoped<OperationalExecution>();
        _ = services.AddScoped<PassScope>();
        return services.BuildServiceProvider();
    }

    static PortiaWorkloadService ScopedWorker(
        ServiceProvider provider,
        CountingJournal? journal,
        ManualTestClock clock,
        IWorkloadCoordinator coordinator,
        ScopedDescriptor first,
        ScopedDescriptor? peer = null,
        ProcessorRuntimeStatusRegistry? status = null,
        CapturingLogger<PortiaWorkloadService>? logger = null
    )
    {
        List<WorkloadRegistration> registrations =
        [
            new(first, "first", WorkloadScope.Global, options =>
            {
                if (journal is null)
                    options.FailureAttemptLimit = 1;
            })
        ];

        if (peer is not null)
        {
            registrations.Add(new WorkloadRegistration(peer, "peer", WorkloadScope.Global,
                options => options.PollInterval = TimeSpan.FromMinutes(1)));
        }

        return new PortiaWorkloadService(provider.GetRequiredService<IServiceScopeFactory>(), registrations,
            provider.GetRequiredService<IServiceProviderIsService>(), [coordinator], timeProvider: clock,
            operationalStore: journal, operationalOptions: new OperationalOptions { JournalRetryDelay = JournalRetryDelay },
            topology: new EmptyApplicationTopology(), workerOptions: new PortiaWorkerOptions { MaxConcurrentPasses = 1 },
            processorRuntime: status, logger: logger);
    }

    sealed class PeerCoordinator(Task acquisitionEntered) : IWorkloadCoordinator
    {
        internal TaskCompletionSource PeerInvoked { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task RunAsync(
            Func<IReadOnlyCollection<WorkloadIdentity>> workloads,
            Func<WorkloadIdentity, CancellationToken, Task> run,
            CancellationToken ct = default
        )
        {
            var first = run(workloads().Single(identity => identity.Name == "first"), ct);

            try
            {
                await acquisitionEntered.WaitAsync(ct);
                var peer = run(workloads().Single(identity => identity.Name == "peer"), ct);
                PeerInvoked.SetResult();
                await peer;
            }
            finally
            {
                await first;
            }
        }
    }

    sealed class PassScope : IAsyncDisposable
    {
        public bool Disposed { get; private set; }
        internal Func<ValueTask>? BeforeDispose { get; set; }

        public async ValueTask DisposeAsync()
        {
            if (BeforeDispose is not null)
                await BeforeDispose();

            Disposed = true;
        }
    }

    sealed class SyntheticOutOfMemoryException(string message) : OutOfMemoryException(message);

    sealed class ScopedDescriptor : IWorkloadDescriptor
    {
        internal PassScope? ProbeScope { get; private set; }
        internal Func<ValueTask>? DisposeProbe { get; init; }
        internal Func<ValueTask>? DisposePass { get; init; }
        internal Func<ProjectionPassResult>? Run { get; init; }
        internal ProjectionCheckpoint NativeCheckpoint { get; set; }
        internal TaskCompletionSource<(PassScope Scope, ProjectionCheckpoint Checkpoint, OperationalSession? Session)> Ran { get; }
            = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Type ComponentType => typeof(ScopedDescriptor);
        public string Kind => ProcessorKinds.Projector;

        public void Bind(IServiceProvider services, WorkloadIdentity identity, string? componentName)
        {
            if (ProbeScope is null)
            {
                ProbeScope = services.GetRequiredService<PassScope>();
                ProbeScope.BeforeDispose = DisposeProbe;
            }
        }

        public EventStreamPattern Pattern(IServiceProvider services) => Source;

        public void Validate(IServiceProvider services, string componentName, ProjectionRunOptions processing)
        {
        }

        public ValueTask<ProjectionCheckpoint> LoadCheckpoint(
            IServiceProvider services,
            ProjectionRunOptions options,
            CancellationToken ct
        ) => ValueTask.FromResult(NativeCheckpoint);

        public ValueTask<ProjectionPassResult> RunPass(
            IServiceProvider services,
            ProjectionRunOptions options,
            ProjectionCheckpoint? checkpoint,
            CancellationToken ct
        )
        {
            var scope = services.GetRequiredService<PassScope>();
            scope.BeforeDispose = DisposePass;
            _ = Ran.TrySetResult((scope, checkpoint!.Value, services.GetService<OperationalExecution>()?.Session));
            return ValueTask.FromResult(Run?.Invoke() ?? new ProjectionPassResult(checkpoint.Value, false));
        }

        public void Register(IServiceCollection services)
        {
        }
    }

    // Counts durable journal writes and whether the first one precedes the first projection commit.
    sealed class CountingJournal : IOperationalStore
    {
        readonly MemoryOperationalStore _inner = new();
        int _exchanges;

        internal MemoryOperationalStore Inner => _inner;

        internal int Exchanges => Volatile.Read(ref _exchanges);
        internal bool FirstExchangeBeforeCommit { get; private set; }
        internal RecordingProjectionTarget? Target { get; set; }
        internal Func<OperationalTarget, CancellationToken, ValueTask>? BeforeRead { get; init; }
        internal Func<OperationalProcessorState, CancellationToken, ValueTask>? BeforeExchange { get; init; }
        internal Action<OperationalProcessorState>? AfterExchange { get; init; }

        public async ValueTask<OperationalProcessorState?> ReadAsync(OperationalTarget target, CancellationToken ct = default)
        {
            if (BeforeRead is not null)
                await BeforeRead(target, ct);

            // Deliberately allow the test provider to finish a read after revocation.
            return await _inner.ReadAsync(target, CancellationToken.None);
        }

        public ValueTask<IReadOnlyList<OperationalProcessorState>> ListAsync(OperationalScope scope, CancellationToken ct = default) =>
            _inner.ListAsync(scope, ct);

        public async ValueTask<bool> CompareExchangeAsync(
            OperationalProcessorState replacement,
            long expectedRevision,
            Guid expectedOwner,
            CancellationToken ct = default
        )
        {
            if (Interlocked.Increment(ref _exchanges) == 1 && Target is { } target)
                FirstExchangeBeforeCommit = target.CommittedCursors.Count == 0;

            if (BeforeExchange is not null)
                await BeforeExchange(replacement, ct);

            // Model providers that can write despite a cancellation request delivered just before the call.
            var exchanged = await _inner.CompareExchangeAsync(replacement, expectedRevision, expectedOwner,
                CancellationToken.None);

            if (exchanged)
                AfterExchange?.Invoke(replacement);

            return exchanged;
        }

        public ValueTask<bool> CommitAsync(
            OperationalProcessorState replacement,
            long expectedRevision,
            Guid ownerSession,
            Guid attemptId,
            string? expectedCheckpoint,
            string? nextCheckpoint,
            CancellationToken ct = default
        ) => _inner.CommitAsync(replacement, expectedRevision, ownerSession, attemptId, expectedCheckpoint,
            nextCheckpoint, ct);
    }
}
