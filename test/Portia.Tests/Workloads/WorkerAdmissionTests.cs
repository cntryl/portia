namespace Cntryl.Portia;

/// <summary>Worker admission reserves each required dependency together.</summary>
public sealed class WorkerAdmissionTests
{
    /// <summary>A saturated communications provider cannot hold a storage permit while queued.</summary>
    [Fact]
    public async Task ShouldSkipBlockedDependencyGivenIndependentDemand()
    {
        // Arrange
        var gate = new WorkerAdmission(8, new ManualTestClock());
        var ct = TestContext.Current.CancellationToken;
        var held = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => gate.EnterAsync(["sms"], false, ct)));
        var blocked = gate.EnterAsync(["sms", "events"], false, ct);

        // Act
        var readers = Enumerable.Range(0, 4).Select(_ => gate.EnterAsync(["events"], false, ct)).ToArray();

        // Assert
        Assert.False(blocked.IsCompleted);
        Assert.All(readers, reader => Assert.True(reader.IsCompletedSuccessfully));

        foreach (var permit in held.Concat(await Task.WhenAll(readers)))
            permit.Dispose();

        (await blocked).Dispose();
    }

    /// <summary>One burst drains to half and recovers one permit after cooldown.</summary>
    [Fact]
    public async Task ShouldDrainAndRecoverGivenConcurrentCapacityFailures()
    {
        // Arrange
        var clock = new ManualTestClock();
        var gate = new WorkerAdmission(8, clock);
        var ct = TestContext.Current.CancellationToken;
        Task<WorkerAdmission.Permit> Enter() => gate.EnterAsync(["events"], false, ct);
        var held = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Enter()));
        var queue = Enumerable.Range(0, 4).Select(_ => Enter()).ToArray();

        // Act
        held[0].Pressure("events");
        held[0].Dispose();
        held[1].Pressure("events");
        held[1].Dispose();
        var draining = queue.Count(task => task.IsCompleted);
        held[2].Dispose();
        held[3].Dispose();
        await Task.WhenAll(queue.Take(2)).WaitAsync(TimeSpan.FromSeconds(2), ct);
        var reduced = queue.Count(task => task.IsCompleted);
        clock.Advance(TimeSpan.FromSeconds(3));
        (await queue[0]).Succeed();
        (await queue[0]).Dispose();

        // Assert
        Assert.Equal(0, draining);
        Assert.Equal(2, reduced);
        await Task.WhenAll(queue).WaitAsync(TimeSpan.FromSeconds(2), ct);

        foreach (var permit in await Task.WhenAll(queue))
            permit.Dispose();
    }

    /// <summary>Continuous wakeups cannot starve ordinary catch-up.</summary>
    [Fact]
    public async Task ShouldServePollGivenEightConsecutiveWakeups()
    {
        // Arrange
        var gate = new WorkerAdmission(1, new ManualTestClock());
        var ct = TestContext.Current.CancellationToken;
        var initial = await gate.EnterAsync([], false, ct);
        var ordinary = gate.EnterAsync([], false, ct);
        var urgent = Enumerable.Range(0, 9).Select(_ => gate.EnterAsync([], true, ct)).ToArray();

        // Act
        initial.Dispose();

        foreach (var pass in urgent.Take(8))
            (await pass.WaitAsync(TimeSpan.FromSeconds(2), ct)).Dispose();

        var next = await Task.WhenAny(ordinary, urgent[8]);

        // Assert
        Assert.Same(ordinary, next);
        (await ordinary).Dispose();
        (await urgent[8]).Dispose();
    }

    /// <summary>Reactor work using a shared checkpoint provider must respond to a busy response.</summary>
    [Fact]
    public async Task ShouldReduceCheckpointTargetGivenFitzBusy()
    {
        // Arrange
        var services = new ServiceCollection();
        await using var client = new FitzClient(new ClientConfig(new Uri("ws://localhost:4090/ws")));
        _ = services.AddPortia().AddFitz(client, fitz => fitz.UseKvCheckpoints("kv://test/checkpoints/worker"));
        await using var provider = services.BuildServiceProvider();
        var descriptor = new WorkloadLifecycleDescriptor(_ => ValueTask.FromResult(default(ProjectionPassResult)), kind: "reactor");
        var registration = new WorkloadRegistration(descriptor, "test", WorkloadScope.Global, null);
        var gate = new WorkerAdmission(64, TimeProvider.System, provider.GetServices<CapacityClassifier>());
        using var pass = await gate.EnterAsync(registration.Dependencies, false, TestContext.Current.CancellationToken);

        // Act
        pass.Fail(new KvException("busy", "busy", null, FitzErrorCodes.KvBusy));

        // Assert
        Assert.Contains(gate.Observe(registration.Dependencies), b => b.Target == 2);
    }

    /// <summary>A revoked waiter cannot sustain demand while the queue is empty.</summary>
    [Fact]
    public async Task ShouldResetUtilizationGivenRevocationWhileQueued()
    {
        // Arrange
        var clock = new ManualTestClock();
        var gate = new WorkerAdmission(8, clock);
        var ct = TestContext.Current.CancellationToken;
        var held = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => gate.EnterAsync(["sms"], false, ct)));
        using var stop = new CancellationTokenSource();
        var queued = gate.EnterAsync(["sms"], false, stop.Token);

        // Act
        await stop.CancelAsync();
        var failure = await Record.ExceptionAsync(() => queued);
        clock.Advance(TimeSpan.FromMinutes(1));
        var next = gate.EnterAsync(["sms"], false, ct);
        held[0].Succeed();
        var observed = gate.Observe(["sms"]).Single();

        foreach (var permit in held)
            permit.Dispose();

        (await next).Dispose();

        // Assert
        Assert.Equal(stop.Token, Assert.IsAssignableFrom<OperationCanceledException>(failure).CancellationToken);
        Assert.Equal(4, observed.Target);
        Assert.Equal(1, observed.Queued);
        Assert.Equal(0, gate.Observe(["sms"]).Single().InFlight);
    }

    /// <summary>An explicit response from a declared provider affects only that provider.</summary>
    [Fact]
    public async Task ShouldIsolateProviderPressureGivenExplicitQueueFullDuringReaction()
    {
        // Arrange
        var services = new ServiceCollection();
        await using var client = new FitzClient(new ClientConfig(new Uri("ws://localhost:4090/ws")));
        _ = services.AddPortia().AddFitz(client);
        await using var provider = services.BuildServiceProvider();
        var gate = new WorkerAdmission(64, TimeProvider.System, provider.GetServices<CapacityClassifier>());
        var identity = new CheckpointIdentity("receipts", EventStreamPattern.ForPattern("test", "orders"));
        var busy = new QueueException("busy", "full", null, FitzErrorCodes.QueueFull);
        var failure = new ProcessorFailureException(identity, ProjectionCheckpoint.Start,
            ProcessorFailureStage.Handling, innerException: busy);
        string[] dependencies = ["events", "operations", "fitz.queue"];
        using var permit = await gate.EnterAsync(dependencies, false, TestContext.Current.CancellationToken);

        // Act
        permit.Fail(failure);

        // Assert
        Assert.Equal([4, 4, 2], gate.Observe(dependencies).Select(budget => budget.Target));
    }

    /// <summary>Re-reading the same peer sample cannot establish sustained pressure.</summary>
    [Fact]
    public void ShouldRequireNewerEvidenceGivenRepeatedLowHint()
    {
        // Arrange
        var clock = new ManualTestClock();
        var gate = new WorkerAdmission(64, clock);
        gate.Register(["events"]);
        var hint = new Dictionary<string, PeerTarget> { ["events"] = new(1, clock.GetUtcNow()) };

        // Act
        gate.Align(hint, false);
        clock.Advance(TimeSpan.FromSeconds(1));
        gate.Align(hint, false);
        var repeated = gate.Targets()["events"];
        hint["events"] = new PeerTarget(1, clock.GetUtcNow());
        gate.Align(hint, false);

        // Assert
        Assert.Equal(4, repeated);
        Assert.Equal(3, gate.Targets()["events"]);
    }

    /// <summary>Unknown outcomes and generic handler failures do not signal capacity pressure.</summary>
    [Fact]
    public async Task ShouldKeepBudgetGivenInconclusiveFailures()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var gate = new WorkerAdmission(8, new ManualTestClock(),
            [new CapacityClassifier(static (error, _) => error is IOException ? "events" : null)]);
        var identity = new CheckpointIdentity("test", EventStreamPattern.ForPattern("test", "events"));
        var inner = new IOException();
        var unknown = new ProcessorFailureException(identity, ProjectionCheckpoint.Start,
            ProcessorFailureStage.Committing, innerException: inner)
        { CommitOutcomeUnknown = true };
        using var permit = await gate.EnterAsync(["events"], false, ct);

        // Act
        permit.Fail(unknown);
        permit.Fail(new TimeoutException("timeout", inner));
        permit.Fail(new OperationCanceledException("cancelled", inner));
        permit.Fail(new ProcessorFailureException(identity, ProjectionCheckpoint.Start,
            ProcessorFailureStage.Handling, innerException: inner));

        // Assert
        Assert.Equal(4, gate.Targets()["events"]);
    }
}
