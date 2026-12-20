using System.Diagnostics.Metrics;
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
    /// <summary>An ensured schedule definition uses the typed key rather than its route hash.</summary>
    [Fact]
    public async Task ShouldBindTypedOperationGivenEnsuredSchedule()
    {
        // Arrange
        var request = new IdentifiedCommand(Uuid.CreateVersion4());
        var serializer = TestJson.ScheduleSerializer(typeof(IdentifiedCommand));
        var client = new TestScheduleClient();
        var scheduler = new FitzRequestScheduler(client, serializer);

        // Act
        _ = await scheduler.EnsureAsync(request,
            new RequestScheduleOptions(new RequestScheduleSpec("* * * * *"), RequestActor.System), TestContext.Current.CancellationToken);
        var first = client.CreatedBody.ToArray();
        _ = await scheduler.EnsureAsync(request,
            new RequestScheduleOptions(new RequestScheduleSpec("* * * * *"), RequestActor.System), TestContext.Current.CancellationToken);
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
        var serializer = TestJson.ScheduleSerializer(typeof(IdentifiedCommand));
        var envelope = serializer.Serialize(request, null, RequestMetadata.FromRequest(request), null);
        var payload = JsonSerializer.SerializeToUtf8Bytes(
            new FitzScheduledRequestEnvelope(FitzScheduledRequestEnvelope.QueueVersion, "portia:system", "Portia",
                envelope.ToArray())
            {
                QueueDeliveryMode = FitzScheduledRequestEnvelope.SingleRecipient
            }, FitzJsonContext.Default.FitzScheduledRequestEnvelope);
        var handoff = new RecordingScheduledHandoff();
        await using var provider = RecordingScheduledHandoff.CreateProvider(new AllowScheduledRequestActorValidator(), handoff);
        var consumer = new FitzScheduledRequestConsumer(new TestScheduleClient(payload, 2), serializer,
            "schedule://test/identity/command/apply", serializer.Catalog,
            provider.GetRequiredService<IServiceScopeFactory>(), TimeProvider.System);

        // Act
        await consumer.RunAsync(TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(2, handoff.Deliveries.Count);
        Assert.All(handoff.Deliveries, delivery => Assert.Equal(RequestMetadata.FromRequest(request), delivery.Metadata));
    }

    /// <summary>Transient validator results and exceptions retry the same firing in fresh scopes.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ShouldRetryWithInjectedClockAndFreshScopesGivenTransientScheduledValidation(bool throws)
    {
        // Arrange
        var serializer = TestJson.ScheduleSerializer(typeof(UniversalAction));
        var payload = ScheduledPayload(serializer);
        var tracker = new ValidatorTracker { ThrowFirst = throws, FailFirstTransiently = !throws };
        var services = new ServiceCollection();
        _ = services.AddSingleton(tracker);
        _ = services.AddScoped<IScheduledRequestActorValidator, ScopedValidator>();
        var handoff = new RecordingScheduledHandoff();
        _ = services.AddSingleton<IScheduledRequestQueueHandoff>(handoff);
        await using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        var clock = new ManualTestClock();
        var consumer = new FitzScheduledRequestConsumer(new TestScheduleClient(payload), serializer,
            "schedule://test/shared/action/run",
            TestJson.ScheduleSerializer(typeof(UniversalAction)).Catalog,
            provider.GetRequiredService<IServiceScopeFactory>(), clock);

        // Act
        var move = consumer.RunAsync(TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(TimeSpan.FromSeconds(1), await clock.WaitForDelayAsync(TestContext.Current.CancellationToken));
        Assert.Equal(1, tracker.Disposed);
        clock.Advance(TimeSpan.FromSeconds(1));

        await move;
        _ = Assert.IsType<UniversalAction>(Assert.Single(handoff.Deliveries).Request);
        Assert.Equal(2, tracker.Instances.Count);
        Assert.Equal(2, tracker.Instances.Distinct().Count());
        Assert.Equal(2, tracker.Disposed);
    }

    /// <summary>A validator retry delay remains cancellable and disposes its failed attempt scope.</summary>
    [Fact]
    public async Task ShouldCancelRetryGivenScheduledValidatorFailingTransiently()
    {
        // Arrange
        var serializer = TestJson.ScheduleSerializer(typeof(UniversalAction));
        var tracker = new ValidatorTracker { AlwaysTransient = true };
        var services = new ServiceCollection();
        _ = services.AddSingleton(tracker);
        _ = services.AddScoped<IScheduledRequestActorValidator, ScopedValidator>();
        var handoff = new RecordingScheduledHandoff();
        _ = services.AddSingleton<IScheduledRequestQueueHandoff>(handoff);
        await using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        var clock = new ManualTestClock();
        var status = new ScheduleRuntimeStatusRegistry();
        const string route = "schedule://test/shared/action/run";
        var consumer = new FitzScheduledRequestConsumer(new TestScheduleClient(ScheduledPayload(serializer)),
            serializer, route,
            TestJson.ScheduleSerializer(typeof(UniversalAction)).Catalog,
            provider.GetRequiredService<IServiceScopeFactory>(), clock, scheduleStatus: status);
        using var cancellation = new CancellationTokenSource();

        // Act
        var move = consumer.RunAsync(cancellation.Token);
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
        var serializer = TestJson.ScheduleSerializer(typeof(UniversalAction));
        var tracker = new ValidatorTracker { TransientAttempts = 3 };
        var services = new ServiceCollection();
        _ = services.AddSingleton(tracker);
        _ = services.AddScoped<IScheduledRequestActorValidator, ScopedValidator>();
        var handoff = new RecordingScheduledHandoff();
        _ = services.AddSingleton<IScheduledRequestQueueHandoff>(handoff);
        await using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        var clock = new ManualTestClock();
        var consumer = new FitzScheduledRequestConsumer(new TestScheduleClient(ScheduledPayload(serializer)),
            serializer, "schedule://test/shared/action/run",
            TestJson.ScheduleSerializer(typeof(UniversalAction)).Catalog,
            provider.GetRequiredService<IServiceScopeFactory>(), clock);

        // Act
        var move = consumer.RunAsync(TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(TimeSpan.FromSeconds(1), await clock.WaitForDelayAsync(TestContext.Current.CancellationToken));
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(TimeSpan.FromSeconds(2), await clock.WaitForDelayAsync(TestContext.Current.CancellationToken));
        clock.Advance(TimeSpan.FromSeconds(2));
        Assert.Equal(TimeSpan.FromSeconds(4), await clock.WaitForDelayAsync(TestContext.Current.CancellationToken));
        Assert.False(move.IsCompleted);
        clock.Advance(TimeSpan.FromSeconds(4));

        await move;
        Assert.Equal(4, tracker.Attempts);
        Assert.Equal(4, tracker.Disposed);
    }

    /// <summary>Long outages cap retry delay and cancellation releases the pending firing.</summary>
    [Fact]
    public async Task ShouldCapBackoffAndCancelGivenScheduledValidationAlwaysTransient()
    {
        // Arrange
        var serializer = TestJson.ScheduleSerializer(typeof(UniversalAction));
        var tracker = new ValidatorTracker { AlwaysTransient = true };
        var services = new ServiceCollection();
        _ = services.AddSingleton(tracker);
        _ = services.AddScoped<IScheduledRequestActorValidator, ScopedValidator>();
        var handoff = new RecordingScheduledHandoff();
        _ = services.AddSingleton<IScheduledRequestQueueHandoff>(handoff);
        await using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        var clock = new ManualTestClock();
        var consumer = new FitzScheduledRequestConsumer(new TestScheduleClient(ScheduledPayload(serializer)),
            serializer, "schedule://test/shared/action/run",
            TestJson.ScheduleSerializer(typeof(UniversalAction)).Catalog,
            provider.GetRequiredService<IServiceScopeFactory>(), clock);
        using var cancellation = new CancellationTokenSource();

        // Act
        var move = consumer.RunAsync(cancellation.Token);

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
        var serializer = TestJson.ScheduleSerializer(typeof(UniversalAction));
        var tracker = new ValidatorTracker { FailFirstTransiently = true };
        var services = new ServiceCollection();
        _ = services.AddSingleton(tracker);
        _ = services.AddScoped<IScheduledRequestActorValidator, ScopedValidator>();
        var handoff = new RecordingScheduledHandoff();
        _ = services.AddSingleton<IScheduledRequestQueueHandoff>(handoff);
        await using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        var clock = new ManualTestClock();
        var consumer = new FitzScheduledRequestConsumer(new TestScheduleClient(ScheduledPayload(serializer), 2),
            serializer, "schedule://test/shared/action/run",
            TestJson.ScheduleSerializer(typeof(UniversalAction)).Catalog,
            provider.GetRequiredService<IServiceScopeFactory>(), clock);

        // Act
        var run = consumer.RunAsync(TestContext.Current.CancellationToken);
        await handoff.FirstDelivery.WaitAsync(TestContext.Current.CancellationToken);

        // Assert
        Assert.Single(handoff.Deliveries);
        Assert.Equal(2, tracker.Attempts);
        Assert.Equal(TimeSpan.FromSeconds(1), await clock.WaitForDelayAsync(TestContext.Current.CancellationToken));

        clock.Advance(TimeSpan.FromSeconds(1));
        await run;
        Assert.Equal(3, tracker.Attempts);
        Assert.Equal(2, handoff.Deliveries.Count);
    }

    /// <summary>A malformed nested request is dropped before actor validation can enter its retry loop.</summary>
    [Fact]
    public async Task ShouldNotValidateActorGivenMalformedScheduledRequestEnvelope()
    {
        // Arrange
        var serializer = TestJson.ScheduleSerializer(typeof(UniversalAction));
        var payload = JsonSerializer.SerializeToUtf8Bytes(
            new FitzScheduledRequestEnvelope(FitzScheduledRequestEnvelope.QueueVersion, "scheduler", "portia", [123])
            {
                QueueDeliveryMode = FitzScheduledRequestEnvelope.SingleRecipient
            },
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
        var handoff = new RecordingScheduledHandoff();
        _ = services.AddSingleton<IScheduledRequestQueueHandoff>(handoff);
        await using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        var consumer = new FitzScheduledRequestConsumer(new TestScheduleClient(payload), serializer,
            "schedule://test/shared/action/run",
            TestJson.ScheduleSerializer(typeof(UniversalAction)).Catalog,
            provider.GetRequiredService<IServiceScopeFactory>(), new ManualTestClock());

        // Act
        await consumer.RunAsync(TestContext.Current.CancellationToken);

        // Assert
        Assert.Empty(handoff.Deliveries);
        Assert.Equal(0, tracker.Attempts);
        Assert.Equal(["lost"], outcomes);
    }

    /// <summary>A definite validator rejection is dropped without scheduling a retry.</summary>
    [Fact]
    public async Task ShouldDropNotificationGivenNonTransientValidatorRejection()
    {
        // Arrange
        var serializer = TestJson.ScheduleSerializer(typeof(UniversalAction));
        var tracker = new ValidatorTracker { AlwaysRejected = true };
        var services = new ServiceCollection();
        _ = services.AddSingleton(tracker);
        _ = services.AddScoped<IScheduledRequestActorValidator, ScopedValidator>();
        var handoff = new RecordingScheduledHandoff();
        _ = services.AddSingleton<IScheduledRequestQueueHandoff>(handoff);
        await using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        var consumer = new FitzScheduledRequestConsumer(new TestScheduleClient(ScheduledPayload(serializer)),
            serializer, "schedule://test/shared/action/run",
            TestJson.ScheduleSerializer(typeof(UniversalAction)).Catalog,
            provider.GetRequiredService<IServiceScopeFactory>(), new ManualTestClock());

        // Act
        await consumer.RunAsync(TestContext.Current.CancellationToken);

        // Assert
        Assert.Empty(handoff.Deliveries);
        Assert.Equal(1, tracker.Disposed);
    }

    /// <summary>Hosted schedule validation gets one disposed dependency-injection scope per firing.</summary>
    [Fact]
    public async Task ShouldResolveAndDisposeDistinctScopedValidatorsGivenScheduledNotifications()
    {
        // Arrange
        var serializer = TestJson.ScheduleSerializer(typeof(UniversalAction));
        var request = serializer.Serialize(new UniversalAction(1), null, RequestMetadata.Create(), null);
        var payload = JsonSerializer.SerializeToUtf8Bytes(
            new FitzScheduledRequestEnvelope(FitzScheduledRequestEnvelope.QueueVersion, "scheduler", "portia", request.ToArray())
            {
                QueueDeliveryMode = FitzScheduledRequestEnvelope.SingleRecipient
            },
            FitzJsonContext.Default.FitzScheduledRequestEnvelope);
        var tracker = new ValidatorTracker();
        var services = new ServiceCollection();
        _ = services.AddSingleton(tracker);
        _ = services.AddScoped<IScheduledRequestActorValidator, ScopedValidator>();
        var handoff = new RecordingScheduledHandoff();
        _ = services.AddSingleton<IScheduledRequestQueueHandoff>(handoff);
        await using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        var consumer = new FitzScheduledRequestConsumer(new TestScheduleClient(payload, 2), serializer,
            "schedule://test/shared/action/run",
            TestJson.ScheduleSerializer(typeof(UniversalAction)).Catalog,
            provider.GetRequiredService<IServiceScopeFactory>(), TimeProvider.System);

        // Act
        await consumer.RunAsync(TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(2, handoff.Deliveries.Count);
        Assert.Equal(2, tracker.Instances.Count);
        Assert.Equal(2, tracker.Instances.Distinct().Count());
        Assert.Equal(2, tracker.Disposed);
    }

    /// <summary>A raw request without the required schedule envelope is dropped and counted as invalid.</summary>
    [Fact]
    public async Task ShouldReportValidationFaultGivenUnwrappedScheduleRequest()
    {
        // Arrange
        var serializer = TestJson.ScheduleSerializer(typeof(UniversalAction));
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
        var serializer = TestJson.ScheduleSerializer(typeof(UniversalAction));
        var request = serializer.Serialize(new UniversalAction(1), null, RequestMetadata.Create(), null);

        // Act
        var payload = JsonSerializer.SerializeToUtf8Bytes(
            new FitzScheduledRequestEnvelope(FitzScheduledRequestEnvelope.QueueVersion, "   ", "Portia", request.ToArray())
            {
                QueueDeliveryMode = FitzScheduledRequestEnvelope.SingleRecipient
            },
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
        var handoff = new RecordingScheduledHandoff();
        await using var provider = RecordingScheduledHandoff.CreateProvider(new AllowScheduledRequestActorValidator(), handoff);
        var consumer = new FitzScheduledRequestConsumer(new TestScheduleClient(payload), serializer,
            "schedule://test/shared/action/run", TestJson.ScheduleSerializer(typeof(UniversalAction)).Catalog,
            provider.GetRequiredService<IServiceScopeFactory>(), TimeProvider.System);
        await consumer.RunAsync(TestContext.Current.CancellationToken);
        Assert.Empty(handoff.Deliveries);

        listener.RecordObservableInstruments();
        lock (lost)
            return [.. lost];
    }

    static ReadOnlyMemory<byte> ScheduledPayload(JsonRequestSerializer serializer)
    {
        var request = serializer.Serialize(new UniversalAction(1), null, RequestMetadata.Create(), null);
        return JsonSerializer.SerializeToUtf8Bytes(
            new FitzScheduledRequestEnvelope(FitzScheduledRequestEnvelope.QueueVersion, "scheduler", "portia", request.ToArray())
            {
                QueueDeliveryMode = FitzScheduledRequestEnvelope.SingleRecipient
            },
            FitzJsonContext.Default.FitzScheduledRequestEnvelope);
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
