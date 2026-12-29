using System.Runtime.CompilerServices;

namespace Cntryl.Portia;

/// <summary>Verifies queue admission, subscription recovery and outcomes for live schedule firings.</summary>
[Collection(TelemetryTestGroup.Name)]
public sealed class FitzScheduleQueueHandoffTests
{
    /// <summary>Queue handoff applies exclusively to schedules with one recipient.</summary>
    [Fact]
    public async Task ShouldRejectQueueHandoffGivenBroadcastSchedule()
    {
        // Arrange
        var serializer = TestJson.Serializer(typeof(UniversalAction));
        var client = new TestScheduleClient();
        var scheduler = new FitzRequestScheduler(client, serializer);
        var spec = new RequestScheduleSpec("* * * * *", RequestScheduleDeliveryMode.Broadcast) { EnqueueOnFiring = true };

        // Act
        var error = await Record.ExceptionAsync(() => scheduler.EnsureAsync(new UniversalAction(1), spec,
            RequestRouteValues.None, RequestActor.System, TestContext.Current.CancellationToken).AsTask());

        // Assert
        Assert.IsType<ArgumentException>(error);
        Assert.True(client.CreatedBody.IsEmpty);
    }

    /// <summary>Both capabilities must be registered before the broker can replace a definition.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ShouldRejectQueueHandoffGivenMissingTransport(bool queueOnly)
    {
        // Arrange
        var serializer = TestJson.Serializer(typeof(UniversalAction));
        var client = new TestScheduleClient();
        var registered = queueOnly ? RequestTransportId.Queue : RequestTransportId.Schedule;
        var missing = queueOnly ? RequestTransportId.Schedule : RequestTransportId.Queue;
        var catalog = TestJson.Catalog(registered, typeof(UniversalAction));
        var scheduler = new FitzRequestScheduler(client, serializer, catalog);
        var spec = new RequestScheduleSpec("* * * * *") { EnqueueOnFiring = true };

        // Act
        var error = await Record.ExceptionAsync(() => scheduler.EnsureAsync(new UniversalAction(1), spec,
            RequestRouteValues.None, RequestActor.System, TestContext.Current.CancellationToken).AsTask());

        // Assert
        Assert.Equal(missing, Assert.IsType<InvalidRequestTransportException>(error).Transport);
        Assert.True(client.CreatedBody.IsEmpty);
    }

    /// <summary>A slow queue handoff bounds the number of firings admitted from a burst.</summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task ShouldBoundQueueHandoffGivenBurstWhilePublisherIsSlow(bool constrained, bool queueLimited)
    {
        // Arrange
        const int burst = 96;
        const string route = "schedule://test/shared/action/run";
        var clock = new ManualTestClock();
        var admission = queueLimited
            ? new WorkerAdmission(4, clock, dependencyCapacities: [new WorkerDependencyCapacity("fitz.queue", 1)])
            : constrained ? new WorkerAdmission(2, clock) : null;

        if (!queueLimited && admission is not null)
        {
            var pressure = new WorkerHostPressureSample(1, 57L * 1024 * 1024, 512L * 1024 * 1024, true, false);
            admission.ObserveHostPressure(pressure);
            admission.ObserveHostPressure(pressure);
        }

        var activeLimit = constrained || queueLimited ? 1 : 32;
        var bufferedLimit = (admission?.Maximum ?? 32) + 1;
        var ct = TestContext.Current.CancellationToken;
        var serializer = TestJson.Serializer(typeof(UniversalAction));
        var catalog = QueueHandoffCatalog();
        var definition = new TestScheduleClient();
        _ = await new FitzRequestScheduler(definition, serializer, catalog).EnsureAsync(new UniversalAction(1),
            new RequestScheduleSpec("* * * * *") { EnqueueOnFiring = true }, RequestRouteValues.None,
            RequestActor.System, ct);
        var publisher = new PausedQueueHandoff(activeLimit);
        var services = new ServiceCollection();
        _ = services.AddSingleton<IScheduledRequestQueueHandoff>(publisher);
        _ = services.AddScoped<IScheduledRequestActorValidator, AllowScheduledRequestActorValidator>();
        await using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        var source = new TestScheduleClient(definition.CreatedBody, burst) { SignalAt = bufferedLimit };
        var status = new ScheduleRuntimeStatusRegistry();
        var consumer = new FitzScheduledRequestConsumer(source, serializer, route, catalog,
            provider.GetRequiredService<IServiceScopeFactory>(), clock, scheduleStatus: status,
            admission: admission);

        // Act
        var drain = DrainAsync();
        var readWhilePaused = 0;

        try
        {
            await publisher.Full.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
            await source.ReadReached.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
            readWhilePaused = source.ReadCount;
        }
        finally
        {
            publisher.Release.TrySetResult();
        }

        var direct = await drain.WaitAsync(TimeSpan.FromSeconds(5), ct);

        // Assert
        Assert.Equal(bufferedLimit, readWhilePaused);
        Assert.Equal(activeLimit, publisher.Peak);
        Assert.Equal(0, direct);
        Assert.Equal(burst, publisher.Deliveries.Count);
        Assert.Equal(burst, publisher.Deliveries.Select(delivery => delivery.Metadata.RequestId).Distinct().Count());
        Assert.All(publisher.Deliveries, delivery =>
        {
            Assert.Equal(route, delivery.ScheduleRoute);
            Assert.Equal(new RequestRouteValues("test", "shared", "action", "run"), delivery.RouteValues);
            Assert.True(RequestActor.IsSystem(delivery.Actor));
        });
        Assert.Equal(burst, status.Observe(route)!.CompletedFirings);

        async Task<int> DrainAsync()
        {
            var count = 0;

            await foreach (var _ in consumer.ReadAsync(ct))
                count++;

            return count;
        }
    }

    /// <summary>Reconnects preserve active publications and those still waiting for admission.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ShouldFinishValidatedHandoffsGivenSubscriptionEnd(bool overflow)
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var clock = new ManualTestClock();
        var serializer = TestJson.Serializer(typeof(UniversalAction));
        var catalog = QueueHandoffCatalog();
        var definition = new TestScheduleClient();
        var scheduler = new FitzRequestScheduler(definition, serializer, catalog);
        var spec = new RequestScheduleSpec("* * * * *") { EnqueueOnFiring = true };
        var route = await scheduler.EnsureAsync(new UniversalAction(1), spec, RequestRouteValues.None, RequestActor.System, ct);
        var original = definition.CreatedBody;
        _ = await scheduler.EnsureAsync(new UniversalAction(2), spec, RequestRouteValues.None, RequestActor.System, ct);
        var source = new TestScheduleClient(original, 2)
        {
            AfterReconnect = definition.CreatedBody,
            Overflow = overflow,
            SignalAt = 3
        };
        var publisher = new PausedQueueHandoff(1);
        var services = new ServiceCollection();
        _ = services.AddSingleton<IScheduledRequestQueueHandoff>(publisher);
        _ = services.AddScoped<IScheduledRequestActorValidator, AllowScheduledRequestActorValidator>();
        await using var provider = services.BuildServiceProvider();
        var gate = new WorkerAdmission(2, clock);
        using var busy = await gate.EnterAsync(["events"], false, ct);
        var status = new ScheduleRuntimeStatusRegistry();
        var consumer = new FitzScheduledRequestConsumer(source, serializer, route, catalog,
            provider.GetRequiredService<IServiceScopeFactory>(), clock, scheduleStatus: status, admission: gate)
        {
            MaintainSubscription = true
        };
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var direct = new List<RequestNotification>();

        // Act
        var run = FitzApplicationWorkers.RetryAsync("schedule", DrainAsync, TimeSpan.FromSeconds(1), clock, null, stop.Token);
        int queued;

        try
        {
            var retry = await clock.WaitForDelayAsync(ct);
            queued = gate.ObserveWorker().Queued;
            clock.Advance(retry);
            await source.ReadReached.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
            _ = publisher.Release.TrySetResult();
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromSeconds(5));

            while (status.Observe(route)?.CompletedFirings != 4)
                await Task.Delay(TimeSpan.FromMilliseconds(10), deadline.Token);
        }
        finally
        {
            await stop.CancelAsync();
            await run.WaitAsync(TimeSpan.FromSeconds(5), ct);
        }

        // Assert
        Assert.Equal(1, queued);
        Assert.Empty(direct);
        Assert.Equal(1, publisher.Peak);
        Assert.Equal([1, 1, 2, 2], publisher.Deliveries.Select(item => ((UniversalAction)item.Request).Value).Order());
        Assert.Equal(4, publisher.Deliveries.Select(item => item.Metadata.RequestId).Distinct().Count());
        Assert.Equal(4, status.Observe(route)!.CompletedFirings);
        Assert.Equal(0, status.Observe(route)!.LostFirings);
        Assert.Equal(0, gate.ObserveWorker().Queued);

        async Task DrainAsync(CancellationToken token)
        {
            await foreach (var item in consumer.ReadAsync(token))
                direct.Add(item);
        }
    }

    /// <summary>Host shutdown cancels both an active publication and the next firing waiting for a slot.</summary>
    [Fact]
    public async Task ShouldReleaseAdmissionGivenCancellationWhileReaderIsBlocked()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var serializer = TestJson.Serializer(typeof(UniversalAction));
        var catalog = QueueHandoffCatalog();
        var definition = new TestScheduleClient();
        var route = await new FitzRequestScheduler(definition, serializer, catalog).EnsureAsync(new UniversalAction(1),
            new RequestScheduleSpec("* * * * *") { EnqueueOnFiring = true }, RequestRouteValues.None,
            RequestActor.System, ct);
        var source = new TestScheduleClient(definition.CreatedBody, 3) { SignalAt = 2 };
        var publisher = new PausedQueueHandoff(1);
        var services = new ServiceCollection();
        _ = services.AddSingleton<IScheduledRequestQueueHandoff>(publisher);
        _ = services.AddScoped<IScheduledRequestActorValidator, AllowScheduledRequestActorValidator>();
        await using var provider = services.BuildServiceProvider();
        var gate = new WorkerAdmission(1, TimeProvider.System);
        var status = new ScheduleRuntimeStatusRegistry();
        var consumer = new FitzScheduledRequestConsumer(source, serializer, route, catalog,
            provider.GetRequiredService<IServiceScopeFactory>(), TimeProvider.System, scheduleStatus: status, admission: gate)
        {
            MaintainSubscription = true
        };
        await using var reader = consumer.ReadAsync(stop.Token).GetAsyncEnumerator(ct);
        var read = reader.MoveNextAsync().AsTask();
        await publisher.Full.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
        await source.ReadReached.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);

        // Act
        await stop.CancelAsync();
        var failure = await Record.ExceptionAsync(() => read.WaitAsync(TimeSpan.FromSeconds(5), ct));

        // Assert
        Assert.IsAssignableFrom<OperationCanceledException>(failure);
        Assert.Empty(publisher.Deliveries);
        Assert.Equal(2, source.ReadCount);
        Assert.Equal(2, status.Observe(route)!.LostFirings);
        Assert.Equal(0, status.Observe(route)!.CompletedFirings);
        Assert.Equal(0, gate.ObserveWorker().Queued);
        Assert.Equal(0, gate.ObserveWorker().InFlight);
    }

    /// <summary>Fitz queue capacity feedback reduces only the budget held by the publisher.</summary>
    [Fact]
    public async Task ShouldReduceQueueAdmissionGivenQueueFull()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var serializer = TestJson.Serializer(typeof(UniversalAction));
        var catalog = QueueHandoffCatalog();
        var definition = new TestScheduleClient();
        _ = await new FitzRequestScheduler(definition, serializer, catalog).EnsureAsync(new UniversalAction(1),
            new RequestScheduleSpec("* * * * *") { EnqueueOnFiring = true }, RequestRouteValues.None,
            RequestActor.System, ct);
        var services = new ServiceCollection();
        await using var client = new FitzClient(new ClientConfig(new Uri("ws://localhost:4090/ws")));
        _ = services.AddPortia().AddFitz(client);
        _ = services.AddSingleton<IScheduledRequestQueueHandoff, FullQueueHandoff>();
        _ = services.AddScoped<IScheduledRequestActorValidator, AllowScheduledRequestActorValidator>();
        await using var provider = services.BuildServiceProvider();
        var gate = new WorkerAdmission(4, TimeProvider.System, provider.GetServices<CapacityClassifier>());
        var status = new ScheduleRuntimeStatusRegistry();
        const string route = "schedule://test/shared/action/run";
        var consumer = new FitzScheduledRequestConsumer(new TestScheduleClient(definition.CreatedBody),
            serializer, route, catalog, provider.GetRequiredService<IServiceScopeFactory>(),
            TimeProvider.System, scheduleStatus: status, admission: gate);
        var direct = new List<RequestNotification>();

        // Act
        await foreach (var item in consumer.ReadAsync(ct))
            direct.Add(item);

        // Assert
        Assert.Empty(direct);
        Assert.Equal(1, status.Observe(route)!.LostFirings);
        Assert.Equal(2, gate.Observe(["fitz.queue"]).Single().Target);
        Assert.Equal(4, gate.ObserveWorker().Target);
        Assert.Equal(0, gate.ObserveWorker().InFlight);
    }

    /// <summary>An unsuccessful handoff counts once and the next firing can still enter the queue.</summary>
    [Fact]
    public async Task ShouldContinueGivenAnUnconfirmedQueueHandoff()
    {
        // Arrange
        const string route = "schedule://test/shared/action/run";
        var ct = TestContext.Current.CancellationToken;
        var serializer = TestJson.Serializer(typeof(UniversalAction));
        var catalog = QueueHandoffCatalog();
        var definition = new TestScheduleClient();
        _ = await new FitzRequestScheduler(definition, serializer, catalog).EnsureAsync(new UniversalAction(1),
            new RequestScheduleSpec("* * * * *") { EnqueueOnFiring = true }, RequestRouteValues.None,
            RequestActor.System, ct);
        var publisher = new UncertainFirstHandoff();
        var services = new ServiceCollection();
        _ = services.AddSingleton<IScheduledRequestQueueHandoff>(publisher);
        _ = services.AddScoped<IScheduledRequestActorValidator, AllowScheduledRequestActorValidator>();
        await using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        var status = new ScheduleRuntimeStatusRegistry();
        var consumer = new FitzScheduledRequestConsumer(new TestScheduleClient(definition.CreatedBody, 2),
            serializer, route, catalog, provider.GetRequiredService<IServiceScopeFactory>(),
            TimeProvider.System, scheduleStatus: status);
        var direct = new List<RequestNotification>();

        // Act
        await foreach (var notification in consumer.ReadAsync(ct))
            direct.Add(notification);

        // Assert
        Assert.Empty(direct);
        Assert.Equal(2, publisher.Attempts);
        var observed = Assert.IsType<ProcessorScheduleStatus>(status.Observe(route));
        Assert.Equal(1, observed.CompletedFirings);
        Assert.Equal(1, observed.LostFirings);
    }

    /// <summary>A blocked direct dispatch leaves queue publication available on the same subscription.</summary>
    /// <param name="stopEarly">Whether host shutdown interrupts the retained direct firings.</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ShouldAcceptQueueFiringGivenDirectAdmissionRemainsBlocked(bool stopEarly)
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var clock = new ManualTestClock();
        var gate = new WorkerAdmission(2, clock, dependencyCapacities: [
            new WorkerDependencyCapacity(WorkerAdmission.Operations, 1)]);
        using var busy = await gate.EnterAsync([WorkerAdmission.Operations], false, ct);
        var serializer = TestJson.Serializer(typeof(UniversalAction));
        var catalog = QueueHandoffCatalog();
        var definition = new TestScheduleClient();
        var scheduler = new FitzRequestScheduler(definition, serializer, catalog);
        var spec = new RequestScheduleSpec("* * * * *");
        var payloads = new List<ReadOnlyMemory<byte>>();
        var route = "";

        for (var i = 1; i <= 7; i++)
        {
            route = await scheduler.EnsureAsync(new UniversalAction(i), spec with { EnqueueOnFiring = i == 7 },
                RequestRouteValues.None, RequestActor.System, ct);
            payloads.Add(definition.CreatedBody);
        }

        var publisher = new PausedQueueHandoff(1);
        publisher.Release.SetResult();
        var services = new ServiceCollection();
        _ = services.AddSingleton<IScheduledRequestQueueHandoff>(publisher);
        _ = services.AddScoped<IScheduledRequestActorValidator, AllowScheduledRequestActorValidator>();
        await using var provider = services.BuildServiceProvider();
        var handler = new UniversalActionHandler();
        using var bus = TestRequestBus.Create(universalActionHandler: handler);
        var status = new ScheduleRuntimeStatusRegistry();
        var source = new TestScheduleClient { Script = Firings };
        var consumer = new FitzScheduledRequestConsumer(source, serializer, route, catalog,
            provider.GetRequiredService<IServiceScopeFactory>(), clock, scheduleStatus: status, admission: gate);
        var runner = new RequestNotificationRunner(consumer,
            RequestDeliveryScopes.Fixed(bus.Bus, new TestRequestActorValidator()), null, gate, status, clock);

        // Act
        var run = runner.RunAsync(stop.Token);
        var blocked = await Record.ExceptionAsync(() => publisher.Full.Task.WaitAsync(TimeSpan.FromSeconds(1), ct));
        var directBeforeCapacity = handler.HandledValues.Count;

        if (stopEarly)
            await stop.CancelAsync();
        else
            busy.Dispose();

        var ended = await Record.ExceptionAsync(() => run.WaitAsync(TimeSpan.FromSeconds(5), ct));
        var observed = status.Observe(route);

        // Assert
        Assert.Null(blocked);
        Assert.Equal(0, directBeforeCapacity);
        Assert.Equal(7, Assert.IsType<UniversalAction>(Assert.Single(publisher.Deliveries).Request).Value);
        Assert.NotNull(observed);
        Assert.Equal(3, observed.SkippedFirings);

        if (stopEarly)
        {
            Assert.IsAssignableFrom<OperationCanceledException>(ended);
            Assert.Empty(handler.HandledValues);
            Assert.Equal(1, observed.CompletedFirings);
            Assert.Equal(3, observed.LostFirings);
        }
        else
        {
            Assert.Null(ended);
            Assert.Equal([1, 2, 3], handler.HandledValues);
            Assert.Equal(4, observed.CompletedFirings);
            Assert.Equal(0, observed.LostFirings);
        }

        Assert.Equal(0, gate.ObserveWorker().Queued);

        async IAsyncEnumerable<ScheduleNotification> Firings([EnumeratorCancellation] CancellationToken token)
        {
            yield return new ScheduleNotification(route, payloads[0]);
            _ = await clock.WaitForDelayAsync(token);

            foreach (var payload in payloads.Skip(1))
                yield return new ScheduleNotification(route, payload);
        }
    }

    static RequestTransportCatalog QueueHandoffCatalog() => new([
        new(typeof(UniversalAction), [RequestTransportId.Schedule, RequestTransportId.Queue],
            new RequestRouteAttribute("test", "shared", "action", "run"), new DiscriminatorAttribute("test.shared.action"))
    ]);

    sealed class PausedQueueHandoff(int limit) : IScheduledRequestQueueHandoff
    {
        readonly Lock _sync = new();
        int _active;

        public int Peak { get; private set; }
        public TaskCompletionSource Full { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public System.Collections.Concurrent.ConcurrentQueue<ScheduledRequestQueueDelivery> Deliveries { get; } = new();

        public async ValueTask EnqueueAsync(ScheduledRequestQueueDelivery delivery, CancellationToken ct)
        {
            lock (_sync)
            {
                Peak = Math.Max(Peak, ++_active);

                if (_active == limit)
                    _ = Full.TrySetResult();
            }

            try
            {
                await Release.Task.WaitAsync(ct);
                Deliveries.Enqueue(delivery);
            }
            finally
            {
                lock (_sync)
                    _active--;
            }
        }
    }

    sealed class FullQueueHandoff : IScheduledRequestQueueHandoff
    {
        public ValueTask EnqueueAsync(ScheduledRequestQueueDelivery delivery, CancellationToken ct) =>
            ValueTask.FromException(new QueueException("busy", "full", null, FitzErrorCodes.QueueFull));
    }

    sealed class UncertainFirstHandoff : IScheduledRequestQueueHandoff
    {
        int _attempts;

        public int Attempts => Volatile.Read(ref _attempts);

        public ValueTask EnqueueAsync(ScheduledRequestQueueDelivery delivery, CancellationToken ct) =>
            Interlocked.Increment(ref _attempts) == 1
                ? ValueTask.FromException(new TimeoutException("Queue acceptance is unknown."))
                : ValueTask.CompletedTask;
    }
}
