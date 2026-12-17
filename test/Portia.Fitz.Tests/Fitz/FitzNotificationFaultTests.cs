using System.Diagnostics.Metrics;
using System.Runtime.CompilerServices;
using System.Security.Claims;
using System.Text.Json;

namespace Cntryl.Portia;

/// <summary>
///     A fired schedule entry a consumer cannot translate is dropped rather than dispatched, so the
///     runner fault it records is what tells an operator the route has a broken entry.
/// </summary>
[Collection(TelemetryTestGroup.Name)]
public sealed class FitzNotificationFaultTests
{
    /// <summary>Queue handoff applies exclusively to schedules with one recipient.</summary>
    [Fact]
    public async Task ShouldRejectQueueHandoffGivenBroadcastSchedule()
    {
        // Arrange
        var serializer = TestJson.Serializer(typeof(UniversalAction));
        var client = new TwoPayloadScheduleClient(ReadOnlyMemory<byte>.Empty);
        var scheduler = new FitzRequestScheduler(client, serializer);
        var spec = new RequestScheduleSpec("* * * * *", RequestScheduleDeliveryMode.Broadcast) { EnqueueOnFiring = true };

        // Act
        var error = await Record.ExceptionAsync(() => scheduler.EnsureAsync(new UniversalAction(1), spec,
            RequestRouteValues.None, RequestActor.System, TestContext.Current.CancellationToken).AsTask());

        // Assert
        Assert.IsType<ArgumentException>(error);
        Assert.True(client.CreatedBody.IsEmpty);
    }

    /// <summary>A schedule-only registration cannot publish firings to a queue.</summary>
    [Fact]
    public async Task ShouldRejectQueueHandoffGivenMissingQueueRegistration()
    {
        // Arrange
        var serializer = TestJson.Serializer(typeof(UniversalAction));
        var client = new TwoPayloadScheduleClient(ReadOnlyMemory<byte>.Empty);
        var catalog = TestJson.Catalog(RequestTransportId.Schedule, typeof(UniversalAction));
        var scheduler = new FitzRequestScheduler(client, serializer, catalog);
        var spec = new RequestScheduleSpec("* * * * *") { EnqueueOnFiring = true };

        // Act
        var error = await Record.ExceptionAsync(() => scheduler.EnsureAsync(new UniversalAction(1), spec,
            RequestRouteValues.None, RequestActor.System, TestContext.Current.CancellationToken).AsTask());

        // Assert
        Assert.IsType<InvalidRequestTransportException>(error);
        Assert.True(client.CreatedBody.IsEmpty);
    }

    /// <summary>A slow queue handoff bounds the number of firings admitted from a burst.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ShouldBoundQueueHandoffGivenBurstWhilePublisherIsSlow(bool constrained)
    {
        // Arrange
        const int burst = 96;
        const string route = "schedule://test/shared/action/run";
        var clock = TimeProvider.System;
        var admission = constrained ? new WorkerAdmission(2, clock) : null;

        if (admission is not null)
        {
            var pressure = new WorkerHostPressureSample(1, 57L * 1024 * 1024, 512L * 1024 * 1024, true, false);
            admission.ObserveHostPressure(pressure);
            admission.ObserveHostPressure(pressure);
        }

        var activeLimit = constrained ? 1 : 32;
        var bufferedLimit = constrained ? 3 : 33;
        var ct = TestContext.Current.CancellationToken;
        var serializer = TestJson.Serializer(typeof(UniversalAction));
        var catalog = QueueHandoffCatalog();
        var definition = new TwoPayloadScheduleClient(ReadOnlyMemory<byte>.Empty);
        _ = await new FitzRequestScheduler(definition, serializer, catalog).EnsureAsync(new UniversalAction(1),
            new RequestScheduleSpec("* * * * *") { EnqueueOnFiring = true }, RequestRouteValues.None,
            RequestActor.System, ct);
        var publisher = new PausedQueueHandoff(activeLimit);
        var services = new ServiceCollection();
        _ = services.AddSingleton<IScheduledRequestQueueHandoff>(publisher);
        _ = services.AddScoped<IScheduledRequestActorValidator, AllowScheduledRequestActorValidator>();
        await using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        var source = new TwoPayloadScheduleClient(definition.CreatedBody, burst);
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
            readWhilePaused = source.ReadCount;
        }
        finally
        {
            publisher.Release.TrySetResult();
        }

        var direct = await drain.WaitAsync(TimeSpan.FromSeconds(5), ct);

        // Assert
        Assert.InRange(readWhilePaused, activeLimit, bufferedLimit);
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

    /// <summary>An unsuccessful handoff counts once and the next firing can still enter the queue.</summary>
    [Fact]
    public async Task ShouldContinueGivenAnUnconfirmedQueueHandoff()
    {
        // Arrange
        const string route = "schedule://test/shared/action/run";
        var ct = TestContext.Current.CancellationToken;
        var serializer = TestJson.Serializer(typeof(UniversalAction));
        var catalog = QueueHandoffCatalog();
        var definition = new TwoPayloadScheduleClient(ReadOnlyMemory<byte>.Empty);
        _ = await new FitzRequestScheduler(definition, serializer, catalog).EnsureAsync(new UniversalAction(1),
            new RequestScheduleSpec("* * * * *") { EnqueueOnFiring = true }, RequestRouteValues.None,
            RequestActor.System, ct);
        var publisher = new UncertainFirstHandoff();
        var services = new ServiceCollection();
        _ = services.AddSingleton<IScheduledRequestQueueHandoff>(publisher);
        _ = services.AddScoped<IScheduledRequestActorValidator, AllowScheduledRequestActorValidator>();
        await using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        var status = new ScheduleRuntimeStatusRegistry();
        var consumer = new FitzScheduledRequestConsumer(new TwoPayloadScheduleClient(definition.CreatedBody),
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

    static RequestTransportCatalog QueueHandoffCatalog() => new([
        new(typeof(UniversalAction), [RequestTransportId.Schedule, RequestTransportId.Queue],
            new RequestRouteAttribute("test", "shared", "action", "run"), new DiscriminatorAttribute("test.shared.action"))
    ]);

    /// <summary>An ensured schedule definition uses the typed key rather than its route hash.</summary>
    [Fact]
    public async Task ShouldBindTypedOperationGivenEnsuredSchedule()
    {
        // Arrange
        var request = new IdentifiedCommand(Uuid.CreateVersion4());
        var serializer = TestJson.Serializer(typeof(IdentifiedCommand));
        var client = new TwoPayloadScheduleClient(ReadOnlyMemory<byte>.Empty);
        var scheduler = new FitzRequestScheduler(client, serializer);

        // Act
        _ = await scheduler.EnsureAsync(request, new RequestScheduleSpec("* * * * *"),
            new RequestRouteValues(), RequestActor.System, TestContext.Current.CancellationToken);
        var first = client.CreatedBody.ToArray();
        _ = await scheduler.EnsureAsync(request, new RequestScheduleSpec("* * * * *"),
            new RequestRouteValues(), RequestActor.System, TestContext.Current.CancellationToken);
        var scheduled = JsonSerializer.Deserialize(client.CreatedBody.Span,
            FitzJsonContext.Default.FitzScheduledRequestEnvelope)!;

        // Assert
        Assert.Equal(first, client.CreatedBody.ToArray());
        Assert.Equal(request.CommandId, serializer.DeserializeEnvelope(scheduled.RequestEnvelope).Metadata.RequestId);
    }

    /// <summary>Repeated firings of a fixed typed operation preserve its key and original lineage.</summary>
    [Fact]
    public async Task ShouldPreserveTypedOperationGivenScheduledFirings()
    {
        // Arrange
        var request = new IdentifiedCommand(Uuid.CreateVersion4());
        var serializer = TestJson.Serializer(typeof(IdentifiedCommand));
        var envelope = serializer.Serialize(request, null, RequestMetadata.FromRequest(request), null);
        var payload = JsonSerializer.SerializeToUtf8Bytes(
            new FitzScheduledRequestEnvelope(1, "portia:system", "Portia",
                envelope.ToArray()), FitzJsonContext.Default.FitzScheduledRequestEnvelope);
        var consumer = new FitzScheduledRequestConsumer(new TwoPayloadScheduleClient(payload), serializer,
            "schedule://test/identity/command/apply",
            TestJson.Catalog(RequestTransportId.Schedule, typeof(IdentifiedCommand)),
            new AllowScheduledRequestActorValidator());

        // Act
        var deliveries = new List<RequestNotification>();

        await foreach (var delivery in consumer.ReadAsync(TestContext.Current.CancellationToken))
            deliveries.Add(delivery);

        // Assert

        Assert.Equal(2, deliveries.Count);
        Assert.All(deliveries, delivery => Assert.Equal(RequestMetadata.FromRequest(request), delivery.Metadata));
    }

    /// <summary>Transient validator results and exceptions retry the same firing in fresh scopes.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ShouldRetryWithInjectedClockAndFreshScopesGivenTransientScheduledValidation(bool throws)
    {
        // Arrange
        var serializer = TestJson.Serializer(typeof(UniversalAction));
        var payload = ScheduledPayload(serializer);
        var tracker = new ValidatorTracker { ThrowFirst = throws, FailFirstTransiently = !throws };
        var services = new ServiceCollection();
        _ = services.AddSingleton(tracker);
        _ = services.AddScoped<IScheduledRequestActorValidator, ScopedValidator>();
        await using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        var clock = new ManualTestClock();
        var consumer = new FitzScheduledRequestConsumer(new OnePayloadScheduleClient(payload), serializer,
            "schedule://test/shared/action/run",
            TestJson.Catalog(RequestTransportId.Schedule, typeof(UniversalAction)),
            provider.GetRequiredService<IServiceScopeFactory>(), clock);
        await using var enumerator = consumer.ReadAsync(TestContext.Current.CancellationToken).GetAsyncEnumerator(TestContext.Current.CancellationToken);

        // Act
        var move = enumerator.MoveNextAsync().AsTask();

        // Assert
        Assert.Equal(TimeSpan.FromSeconds(1), await clock.WaitForDelayAsync(TestContext.Current.CancellationToken));
        Assert.Equal(1, tracker.Disposed);
        clock.Advance(TimeSpan.FromSeconds(1));

        Assert.True(await move);
        _ = Assert.IsType<UniversalAction>(enumerator.Current.Request);
        Assert.Equal(2, tracker.Instances.Count);
        Assert.Equal(2, tracker.Instances.Distinct().Count());
        Assert.Equal(2, tracker.Disposed);
    }

    /// <summary>A validator retry delay remains cancellable and disposes its failed attempt scope.</summary>
    [Fact]
    public async Task ShouldCancelRetryGivenScheduledValidatorFailingTransiently()
    {
        // Arrange
        var serializer = TestJson.Serializer(typeof(UniversalAction));
        var tracker = new ValidatorTracker { AlwaysTransient = true };
        var services = new ServiceCollection();
        _ = services.AddSingleton(tracker);
        _ = services.AddScoped<IScheduledRequestActorValidator, ScopedValidator>();
        await using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        var clock = new ManualTestClock();
        var status = new ScheduleRuntimeStatusRegistry();
        const string route = "schedule://test/shared/action/run";
        var consumer = new FitzScheduledRequestConsumer(new OnePayloadScheduleClient(ScheduledPayload(serializer)),
            serializer, route,
            TestJson.Catalog(RequestTransportId.Schedule, typeof(UniversalAction)),
            provider.GetRequiredService<IServiceScopeFactory>(), clock, scheduleStatus: status);
        using var cancellation = new CancellationTokenSource();
        await using var enumerator = consumer.ReadAsync(cancellation.Token).GetAsyncEnumerator(TestContext.Current.CancellationToken);

        // Act
        var move = enumerator.MoveNextAsync().AsTask();
        var delay = await clock.WaitForDelayAsync(TestContext.Current.CancellationToken);
        await cancellation.CancelAsync();
        var failure = await Record.ExceptionAsync(() => move);

        // Assert
        Assert.Equal(TimeSpan.FromSeconds(1), delay);
        Assert.IsAssignableFrom<OperationCanceledException>(failure);
        Assert.Equal(1, tracker.Disposed);
        Assert.Equal(1, status.Observe(route)?.LostFirings);
    }

    /// <summary>A transient validator outage longer than three attempts must not discard a live firing.</summary>
    [Fact]
    public async Task ShouldKeepRetryingUntilValidatorRecoversGivenTransientScheduledValidation()
    {
        // Arrange
        var serializer = TestJson.Serializer(typeof(UniversalAction));
        var tracker = new ValidatorTracker { TransientAttempts = 3 };
        var services = new ServiceCollection();
        _ = services.AddSingleton(tracker);
        _ = services.AddScoped<IScheduledRequestActorValidator, ScopedValidator>();
        await using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        var clock = new ManualTestClock();
        var consumer = new FitzScheduledRequestConsumer(new OnePayloadScheduleClient(ScheduledPayload(serializer)),
            serializer, "schedule://test/shared/action/run",
            TestJson.Catalog(RequestTransportId.Schedule, typeof(UniversalAction)),
            provider.GetRequiredService<IServiceScopeFactory>(), clock);
        await using var enumerator = consumer.ReadAsync(TestContext.Current.CancellationToken).GetAsyncEnumerator(TestContext.Current.CancellationToken);

        // Act
        var move = enumerator.MoveNextAsync().AsTask();

        // Assert
        Assert.Equal(TimeSpan.FromSeconds(1), await clock.WaitForDelayAsync(TestContext.Current.CancellationToken));
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(TimeSpan.FromSeconds(2), await clock.WaitForDelayAsync(TestContext.Current.CancellationToken));
        clock.Advance(TimeSpan.FromSeconds(2));
        Assert.Equal(TimeSpan.FromSeconds(4), await clock.WaitForDelayAsync(TestContext.Current.CancellationToken));
        Assert.False(move.IsCompleted);
        clock.Advance(TimeSpan.FromSeconds(4));

        Assert.True(await move);
        Assert.Equal(4, tracker.Attempts);
        Assert.Equal(4, tracker.Disposed);
    }

    /// <summary>Long outages cap retry delay and cancellation releases the pending firing.</summary>
    [Fact]
    public async Task ShouldCapBackoffAndCancelGivenScheduledValidationAlwaysTransient()
    {
        // Arrange
        var serializer = TestJson.Serializer(typeof(UniversalAction));
        var tracker = new ValidatorTracker { AlwaysTransient = true };
        var services = new ServiceCollection();
        _ = services.AddSingleton(tracker);
        _ = services.AddScoped<IScheduledRequestActorValidator, ScopedValidator>();
        await using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        var clock = new ManualTestClock();
        var consumer = new FitzScheduledRequestConsumer(new OnePayloadScheduleClient(ScheduledPayload(serializer)),
            serializer, "schedule://test/shared/action/run",
            TestJson.Catalog(RequestTransportId.Schedule, typeof(UniversalAction)),
            provider.GetRequiredService<IServiceScopeFactory>(), clock);
        using var cancellation = new CancellationTokenSource();
        await using var enumerator = consumer.ReadAsync(cancellation.Token).GetAsyncEnumerator(TestContext.Current.CancellationToken);

        // Act
        var move = enumerator.MoveNextAsync().AsTask();

        // Assert
        foreach (var seconds in new[] { 1, 2, 4, 8, 16 })
        {
            Assert.Equal(TimeSpan.FromSeconds(seconds), await clock.WaitForDelayAsync(TestContext.Current.CancellationToken));
            clock.Advance(TimeSpan.FromSeconds(seconds));
        }

        Assert.Equal(TimeSpan.FromSeconds(30), await clock.WaitForDelayAsync(TestContext.Current.CancellationToken));
        Assert.False(move.IsCompleted);
        await cancellation.CancelAsync();
        _ = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => move);
        Assert.Equal(tracker.Attempts, tracker.Disposed);
    }

    /// <summary>
    ///     A firing waiting out a validator backoff does not hold the route: the next firing is validated
    ///     and delivered first, and the earlier firing is still delivered once its retry succeeds.
    /// </summary>
    [Fact]
    public async Task ShouldDeliverLaterFiringGivenEarlierFiringWaitingToRetryValidation()
    {
        // Arrange
        var serializer = TestJson.Serializer(typeof(UniversalAction));
        var tracker = new ValidatorTracker { FailFirstTransiently = true };
        var services = new ServiceCollection();
        _ = services.AddSingleton(tracker);
        _ = services.AddScoped<IScheduledRequestActorValidator, ScopedValidator>();
        await using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        var clock = new ManualTestClock();
        var consumer = new FitzScheduledRequestConsumer(new TwoPayloadScheduleClient(ScheduledPayload(serializer)),
            serializer, "schedule://test/shared/action/run",
            TestJson.Catalog(RequestTransportId.Schedule, typeof(UniversalAction)),
            provider.GetRequiredService<IServiceScopeFactory>(), clock);

        // Act
        await using var enumerator = consumer.ReadAsync(TestContext.Current.CancellationToken).GetAsyncEnumerator(TestContext.Current.CancellationToken);

        // Assert
        Assert.True(await enumerator.MoveNextAsync());
        Assert.Equal(2, tracker.Attempts);
        Assert.Equal(TimeSpan.FromSeconds(1), await clock.WaitForDelayAsync(TestContext.Current.CancellationToken));

        var move = enumerator.MoveNextAsync().AsTask();
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.True(await move);
        Assert.Equal(3, tracker.Attempts);
        Assert.False(await enumerator.MoveNextAsync());
    }

    /// <summary>A malformed nested request is dropped before actor validation can enter its retry loop.</summary>
    [Fact]
    public async Task ShouldNotValidateActorGivenMalformedScheduledRequestEnvelope()
    {
        // Arrange
        var serializer = TestJson.Serializer(typeof(UniversalAction));
        var payload = JsonSerializer.SerializeToUtf8Bytes(
            new FitzScheduledRequestEnvelope(1, "scheduler", "portia", [123]),
            FitzJsonContext.Default.FitzScheduledRequestEnvelope);
        var tracker = new ValidatorTracker { AlwaysTransient = true };
        var outcomes = new List<string>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = static (instrument, meter) =>
        {
            if (instrument.Meter.Name == PortiaTelemetry.SourceName &&
                instrument.Name == "portia.schedule.firing.count")
            {
                meter.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((_, _, tags, _) =>
        {
            foreach (var tag in tags)
            {
                if (tag.Key == "portia.outcome" && tag.Value is string outcome)
                    outcomes.Add(outcome);
            }
        });
        listener.Start();
        var services = new ServiceCollection();
        _ = services.AddSingleton(tracker);
        _ = services.AddScoped<IScheduledRequestActorValidator, ScopedValidator>();
        await using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        var consumer = new FitzScheduledRequestConsumer(new OnePayloadScheduleClient(payload), serializer,
            "schedule://test/shared/action/run",
            TestJson.Catalog(RequestTransportId.Schedule, typeof(UniversalAction)),
            provider.GetRequiredService<IServiceScopeFactory>(), new ManualTestClock());

        // Act
        await using var enumerator = consumer.ReadAsync(TestContext.Current.CancellationToken).GetAsyncEnumerator(TestContext.Current.CancellationToken);

        // Assert
        Assert.False(await enumerator.MoveNextAsync());
        Assert.Equal(0, tracker.Attempts);
        Assert.Equal(["lost"], outcomes);
    }

    /// <summary>A definite validator rejection is dropped without scheduling a retry.</summary>
    [Fact]
    public async Task ShouldDropNotificationGivenNonTransientValidatorRejection()
    {
        // Arrange
        var serializer = TestJson.Serializer(typeof(UniversalAction));
        var tracker = new ValidatorTracker { AlwaysRejected = true };
        var services = new ServiceCollection();
        _ = services.AddSingleton(tracker);
        _ = services.AddScoped<IScheduledRequestActorValidator, ScopedValidator>();
        await using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        var consumer = new FitzScheduledRequestConsumer(new OnePayloadScheduleClient(ScheduledPayload(serializer)),
            serializer, "schedule://test/shared/action/run",
            TestJson.Catalog(RequestTransportId.Schedule, typeof(UniversalAction)),
            provider.GetRequiredService<IServiceScopeFactory>(), new ManualTestClock());

        // Act
        await using var enumerator = consumer.ReadAsync(TestContext.Current.CancellationToken).GetAsyncEnumerator(TestContext.Current.CancellationToken);

        // Assert
        Assert.False(await enumerator.MoveNextAsync());
        Assert.Equal(1, tracker.Disposed);
    }

    /// <summary>Hosted schedule validation gets one disposed dependency-injection scope per firing.</summary>
    [Fact]
    public async Task ShouldResolveAndDisposeDistinctScopedValidatorsGivenScheduledNotifications()
    {
        // Arrange
        var serializer = TestJson.Serializer(typeof(UniversalAction));
        var request = serializer.Serialize(new UniversalAction(1), null, RequestMetadata.Create(), null);
        var payload = JsonSerializer.SerializeToUtf8Bytes(
            new FitzScheduledRequestEnvelope(1, "scheduler", "portia", request.ToArray()),
            FitzJsonContext.Default.FitzScheduledRequestEnvelope);
        var tracker = new ValidatorTracker();
        var services = new ServiceCollection();
        _ = services.AddSingleton(tracker);
        _ = services.AddScoped<IScheduledRequestActorValidator, ScopedValidator>();
        await using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        var consumer = new FitzScheduledRequestConsumer(new TwoPayloadScheduleClient(payload), serializer,
            "schedule://test/shared/action/run",
            TestJson.Catalog(RequestTransportId.Schedule, typeof(UniversalAction)),
            provider.GetRequiredService<IServiceScopeFactory>(), TimeProvider.System);

        var delivered = 0;

        // Act
        await foreach (var _ in consumer.ReadAsync(TestContext.Current.CancellationToken))
            delivered++;

        // Assert
        Assert.Equal(2, delivered);
        Assert.Equal(2, tracker.Instances.Count);
        Assert.Equal(2, tracker.Instances.Distinct().Count());
        Assert.Equal(2, tracker.Disposed);
    }

    /// <summary>A raw request without the required schedule envelope is dropped and counted as invalid.</summary>
    [Fact]
    public async Task ShouldReportValidationFaultGivenUnwrappedScheduleRequest()
    {
        // Arrange
        var serializer = TestJson.Serializer(typeof(UniversalAction));
        var payload = serializer.Serialize(new UniversalAction(1), "unwrapped-token", RequestMetadata.Create(), null);

        // Act
        var outcomes = await DrainAsync(serializer, payload);

        // Assert
        Assert.Equal([("unknown", "schedule", "lost")], outcomes);
    }

    /// <summary>Verifies an envelope without a complete system identity is dropped and counted the same way.</summary>
    [Fact]
    public async Task ShouldReportValidationFaultGivenIncompleteSystemIdentity()
    {
        // Arrange
        var serializer = TestJson.Serializer(typeof(UniversalAction));
        var request = serializer.Serialize(new UniversalAction(1), null, RequestMetadata.Create(), null);

        // Act
        var payload = JsonSerializer.SerializeToUtf8Bytes(
            new FitzScheduledRequestEnvelope(1, "   ", "Portia", request.ToArray()),
            FitzJsonContext.Default.FitzScheduledRequestEnvelope);

        // Assert
        Assert.Equal([("unknown", "schedule", "lost")], await DrainAsync(serializer, payload));
    }

    static async Task<List<(string Request, string Transport, string Outcome)>> DrainAsync(
        IRequestDeserializer serializer,
        ReadOnlyMemory<byte> payload
    )
    {
        var lost = new List<(string, string, string)>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, meterListener) =>
        {
            if (instrument.Meter.Name == PortiaTelemetry.SourceName &&
                instrument.Name == "portia.request.delivery.count")
            {
                meterListener.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((_, _, tags, _) =>
        {
            var values = tags.ToArray();
            lock (lost)
                lost.Add(((string)values[0].Value!, (string)values[1].Value!, (string)values[2].Value!));
        });
        listener.Start();
        var consumer = new FitzScheduledRequestConsumer(new OnePayloadScheduleClient(payload), serializer,
            "schedule://test/shared/action/run",
            TestJson.Catalog(RequestTransportId.Schedule, typeof(UniversalAction)),
            new AllowScheduledRequestActorValidator());

        await foreach (var _ in consumer.ReadAsync())
            Assert.Fail("A schedule entry that cannot be translated must not be dispatched.");

        listener.RecordObservableInstruments();
        lock (lost)
            return [.. lost];
    }

    static ReadOnlyMemory<byte> ScheduledPayload(JsonRequestSerializer serializer)
    {
        var request = serializer.Serialize(new UniversalAction(1), null, RequestMetadata.Create(), null);
        return JsonSerializer.SerializeToUtf8Bytes(
            new FitzScheduledRequestEnvelope(1, "scheduler", "portia", request.ToArray()),
            FitzJsonContext.Default.FitzScheduledRequestEnvelope);
    }

    sealed class OnePayloadScheduleClient(ReadOnlyMemory<byte> payload) : IScheduleClient
    {
        public Task<ScheduleSubscription> SubscribeAsync(string selector, CancellationToken ct = default) =>
            Task.FromResult(new ScheduleSubscription(selector, Notifications(selector, ct),
                _ => ValueTask.CompletedTask, Task.CompletedTask));

        public Task<string?> CreateAsync(
            string route,
            string cron,
            ScheduleDeliveryMode mode,
            ReadOnlyMemory<byte> body,
            CancellationToken ct = default
        ) => throw new NotSupportedException();

        public Task CancelAsync(string id, CancellationToken ct = default) => throw new NotSupportedException();

        public Task CreateBatchAsync(IReadOnlyList<ScheduleEntry> entries, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<ScheduleListPage> ListAsync(string? continuation, ulong? limit, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<IReadOnlyList<ScheduleEntry>> ListBySelectorAsync(
            string selector,
            CancellationToken ct = default
        ) => throw new NotSupportedException();

        async IAsyncEnumerable<ScheduleNotification> Notifications(
            string route,
            [EnumeratorCancellation] CancellationToken ct
        )
        {
            await Task.Yield();
            ct.ThrowIfCancellationRequested();
            yield return new ScheduleNotification(route, payload);
        }
    }

    sealed class TwoPayloadScheduleClient(ReadOnlyMemory<byte> payload, int firingCount = 2) : IScheduleClient
    {
        int _readCount;
        public ReadOnlyMemory<byte> CreatedBody { get; private set; }
        public int ReadCount => Volatile.Read(ref _readCount);

        public Task<ScheduleSubscription> SubscribeAsync(string selector, CancellationToken ct = default) =>
            Task.FromResult(new ScheduleSubscription(selector, Notifications(selector, ct),
                _ => ValueTask.CompletedTask, Task.CompletedTask));

        public Task<string?> CreateAsync(
            string route,
            string cron,
            ScheduleDeliveryMode mode,
            ReadOnlyMemory<byte> body,
            CancellationToken ct = default
        )
        {
            CreatedBody = body;
            return Task.FromResult<string?>(route);
        }

        public Task CancelAsync(string id, CancellationToken ct = default) => throw new NotSupportedException();

        public Task CreateBatchAsync(IReadOnlyList<ScheduleEntry> entries, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<ScheduleListPage> ListAsync(string? continuation, ulong? limit, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<IReadOnlyList<ScheduleEntry>> ListBySelectorAsync(
            string selector,
            CancellationToken ct = default
        ) => throw new NotSupportedException();

        async IAsyncEnumerable<ScheduleNotification> Notifications(
            string route,
            [EnumeratorCancellation] CancellationToken ct
        )
        {
            await Task.Yield();

            for (var i = 0; i < firingCount; i++)
            {
                ct.ThrowIfCancellationRequested();
                Interlocked.Increment(ref _readCount);
                yield return new ScheduleNotification(route, payload);
            }
        }
    }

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

    sealed class UncertainFirstHandoff : IScheduledRequestQueueHandoff
    {
        int _attempts;

        public int Attempts => Volatile.Read(ref _attempts);

        public ValueTask EnqueueAsync(ScheduledRequestQueueDelivery delivery, CancellationToken ct) =>
            Interlocked.Increment(ref _attempts) == 1
                ? ValueTask.FromException(new TimeoutException("Queue acceptance is unknown."))
                : ValueTask.CompletedTask;
    }

    // Deferred validator retries run concurrently with the route's read loop, so every count is guarded.
    sealed class ValidatorTracker
    {
        readonly Lock _gate = new();
        readonly List<Guid> _instances = [];
        int _attempts;
        int _disposed;

        public List<Guid> Instances
        {
            get
            {
                lock (_gate)
                    return [.. _instances];
            }
        }

        public int Disposed
        {
            get
            {
                lock (_gate)
                    return _disposed;
            }
        }

        public int Attempts
        {
            get
            {
                lock (_gate)
                    return _attempts;
            }
        }

        public bool ThrowFirst { get; init; }
        public bool FailFirstTransiently { get; init; }
        public bool AlwaysTransient { get; init; }
        public int TransientAttempts { get; init; }
        public bool AlwaysRejected { get; init; }

        public int RecordAttempt(Guid instance)
        {
            lock (_gate)
            {
                _instances.Add(instance);
                return ++_attempts;
            }
        }

        public void RecordDisposed()
        {
            lock (_gate)
                _disposed++;
        }
    }

    sealed class ScopedValidator(ValidatorTracker tracker) : IScheduledRequestActorValidator, IDisposable
    {
        readonly Guid _id = Guid.NewGuid();

        public void Dispose() => tracker.RecordDisposed();

        public ValueTask<Result<ClaimsPrincipal>> ValidateAsync(
            string route,
            string subject,
            string issuer,
            CancellationToken ct = default
        )
        {
            var attempt = tracker.RecordAttempt(_id);

            if (tracker.ThrowFirst && attempt == 1)
                throw new IOException("identity provider unavailable");

            if (tracker.AlwaysTransient || attempt <= tracker.TransientAttempts ||
                (tracker.FailFirstTransiently && attempt == 1))
            {
                return ValueTask.FromResult(Result<ClaimsPrincipal>.Failure(
                    new RequestError(RequestErrorKind.Conflict, "identity provider unavailable", true)));
            }

            if (tracker.AlwaysRejected)
            {
                return ValueTask.FromResult(Result<ClaimsPrincipal>.Failure(
                    new RequestError(RequestErrorKind.Unauthorized, "identity rejected")));
            }

            return ValueTask.FromResult(Result<ClaimsPrincipal>.Success(RequestActor.CreateSystem(subject, issuer)));
        }
    }
}
