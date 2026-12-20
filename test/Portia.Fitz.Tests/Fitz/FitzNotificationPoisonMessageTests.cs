using System.Diagnostics.Metrics;
using System.Runtime.CompilerServices;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;

namespace Cntryl.Portia;

/// <summary>
///     Covers what a Fitz schedule consumer does with a payload it cannot deserialize.
///     Neither transport redelivers, so a malformed message is lost either way — but losing it must
///     not also end the enumeration and take every later delivery with it.
/// </summary>
[Collection(TelemetryTestGroup.Name)]
public sealed class FitzNotificationPoisonMessageTests
{
    /// <summary>A scheduled request that did not declare schedule delivery is lost before dispatch.</summary>
    [Fact]
    public async Task ShouldDropScheduleGivenDeclaredTransportMismatch()
    {
        // Arrange
        var serializer = TestJson.Serializer(typeof(UniversalAction));

        // Act
        var delivered = await DeliverAsync(
            new ScriptedScheduleClient([ScheduleEnvelope(serializer)]), serializer,
            "schedule://test/shared/action/run",
            TestJson.Catalog(RequestTransportId.Callable, typeof(UniversalAction)),
            new AllowScheduledRequestActorValidator());

        // Assert
        Assert.Empty(delivered);
    }

    /// <summary>
    ///     A fired request whose own declared schedule route is not the fired route is lost before its
    ///     system identity is validated, so a route's approved principal never runs another route's request.
    /// </summary>
    [Fact]
    public async Task ShouldDropScheduleGivenRequestDeclaredForAnotherRoute()
    {
        // Arrange
        var serializer = TestJson.Serializer(typeof(UniversalAction));
        var validator = new CountingScheduledValidator();
        using var meter = ListenToLost(out var lost);

        // Act
        var delivered = await DeliverAsync(
            new ScriptedScheduleClient([ScheduleEnvelope(serializer)]), serializer,
            "schedule://test/billing/invoices/generate",
            ScheduleCatalog(), validator);

        // Assert
        Assert.Empty(delivered);
        Assert.Equal(0, validator.Calls);
        Assert.Equal(["schedule"], lost);
    }

    /// <summary>
    ///     A wildcard segment only admits the fired route's value for that segment; a literal segment
    ///     that differs still loses the firing before validation.
    /// </summary>
    [Fact]
    public async Task ShouldDropScheduleGivenWildcardRequestWhoseLiteralSegmentDiffers()
    {
        // Arrange
        var serializer = TestJson.Serializer(typeof(UniversalAction));
        var validator = new CountingScheduledValidator();
        using var meter = ListenToLost(out var lost);

        // Act
        var delivered = await DeliverAsync(
            new ScriptedScheduleClient([ScheduleEnvelope(serializer)]), serializer,
            "schedule://t1/billing/action/run", WildcardRealmCatalog(), validator);

        // Assert
        Assert.Empty(delivered);
        Assert.Equal(0, validator.Calls);
        Assert.Equal(["schedule"], lost);
    }

    /// <summary>A fired route that differs from the declared route only in case is not the declared route.</summary>
    [Fact]
    public async Task ShouldDropScheduleGivenFiredRouteThatDiffersOnlyInCase()
    {
        // Arrange
        var serializer = TestJson.Serializer(typeof(UniversalAction));
        var validator = new CountingScheduledValidator();
        using var meter = ListenToLost(out var lost);

        // Act
        var delivered = await DeliverAsync(
            new ScriptedScheduleClient([ScheduleEnvelope(serializer)]), serializer,
            "schedule://test/Shared/action/run",
            ScheduleCatalog(), validator);

        // Assert
        Assert.Empty(delivered);
        Assert.Equal(0, validator.Calls);
        Assert.Equal(["schedule"], lost);
    }

    /// <summary>A firing lost to a route mismatch records a runner fault, so the loss has a logged reason.</summary>
    [Fact]
    public async Task ShouldRecordARunnerFaultGivenScheduleRequestDeclaredForAnotherRoute()
    {
        // Arrange
        var serializer = TestJson.Serializer(typeof(UniversalAction));
        var logger = new CapturingLogger<FitzScheduledRequestConsumer>();

        // Act
        var delivered = await DeliverAsync(
            new ScriptedScheduleClient([ScheduleEnvelope(serializer)]), serializer,
            "schedule://test/billing/invoices/generate",
            ScheduleCatalog(),
            new AllowScheduledRequestActorValidator(), logger);

        // Assert
        Assert.Empty(delivered);
        Assert.Equal([(1002, LogLevel.Error), (1004, LogLevel.Warning)], logger.Events);
    }

    /// <summary>
    ///     Verifies a malformed fired schedule entry is skipped, whose envelope has a second layer that can
    ///     fail independently of the request payload inside it.
    /// </summary>
    [Fact]
    public async Task ShouldSkipEntryAndKeepReadingGivenUndeserializableScheduleEntry()
    {
        // Arrange
        var serializer = TestJson.Serializer(typeof(UniversalAction));
        var logger = new CapturingLogger<FitzScheduledRequestConsumer>();
        // Act
        var delivered = await DeliverAsync(
            new ScriptedScheduleClient([Encoding.UTF8.GetBytes("{}"), ScheduleEnvelope(serializer)]),
            serializer, "schedule://test/shared/action/run",
            ScheduleCatalog(),
            new AllowScheduledRequestActorValidator(), logger);

        // Assert
        _ = Assert.Single(delivered);
        _ = Assert.IsType<UniversalAction>(delivered[0].Request);
        Assert.Equal([(1002, LogLevel.Error), (1004, LogLevel.Warning)], logger.Events);
    }

    /// <summary>G1-retryable: A retryable scheduled envelope is lost without actor validation and processing continues.</summary>
    [Fact]
    public async Task ShouldRecordLostWithoutValidationAndContinueGivenRetryableScheduledEnvelopeFailure()
    {
        // Arrange
        var serializer = TestJson.Serializer(typeof(UniversalAction));
        var validator = new CountingScheduledValidator();
        using var meter = ListenToLost(out var lost);
        // Act
        var delivered = await DeliverAsync(new ScriptedScheduleClient([
                ScheduleEnvelope(UnsupportedEnvelope(serializer)), ScheduleEnvelope(serializer)
            ]), serializer, "schedule://test/shared/action/run",
            ScheduleCatalog(), validator);

        // Assert
        _ = Assert.Single(delivered);
        Assert.Equal(1, validator.Calls);
        Assert.Equal(["schedule"], lost);
    }

    static async Task<IReadOnlyList<ScheduledRequestQueueDelivery>> DeliverAsync(
        ScriptedScheduleClient source,
        JsonRequestSerializer serializer,
        string route,
        RequestTransportCatalog catalog,
        IScheduledRequestActorValidator validator,
        ILogger<FitzScheduledRequestConsumer>? logger = null
    )
    {
        var handoff = new RecordingScheduledHandoff();
        await using var provider = RecordingScheduledHandoff.CreateProvider(validator, handoff);
        var consumer = new FitzScheduledRequestConsumer(source, serializer, route, catalog,
            provider.GetRequiredService<IServiceScopeFactory>(), TimeProvider.System, logger);
        await consumer.RunAsync(TestContext.Current.CancellationToken);
        return handoff.Deliveries;
    }

    static RequestTransportCatalog ScheduleCatalog() =>
        new([new RequestTransportRegistration(typeof(UniversalAction), [RequestTransportId.Schedule, RequestTransportId.Queue],
            new RequestRouteAttribute("test", "shared", "action", "run"), new DiscriminatorAttribute("test.shared.universal-action"))]);

    static RequestTransportCatalog WildcardRealmCatalog() => new([
        new RequestTransportRegistration(typeof(UniversalAction), [RequestTransportId.Schedule, RequestTransportId.Queue],
            new RequestRouteAttribute("*", "shared", "action", "run"),
            new DiscriminatorAttribute("test.shared.universal-action"))
    ]);

    static ReadOnlyMemory<byte> Envelope(JsonRequestSerializer serializer) =>
        serializer.Serialize(new UniversalAction(1), null, RequestMetadata.Create(), null);

    static ReadOnlyMemory<byte> ScheduleEnvelope(JsonRequestSerializer serializer) =>
        ScheduleEnvelope(Envelope(serializer));

    static ReadOnlyMemory<byte> ScheduleEnvelope(ReadOnlyMemory<byte> envelope) =>
        JsonSerializer.SerializeToUtf8Bytes(
            new FitzScheduledRequestEnvelope(FitzScheduledRequestEnvelope.QueueVersion, "portia:system", "Portia", envelope.ToArray())
            {
                QueueDeliveryMode = FitzScheduledRequestEnvelope.SingleRecipient
            },
            FitzJsonContext.Default.FitzScheduledRequestEnvelope);

    static ReadOnlyMemory<byte> UnsupportedEnvelope(JsonRequestSerializer serializer)
    {
        var envelope = JsonNode.Parse(Envelope(serializer).Span)!.AsObject();
        envelope["version"] = 3;
        _ = envelope.Remove("contract");
        return Encoding.UTF8.GetBytes(envelope.ToJsonString());
    }

    static MeterListener ListenToLost(out List<string> transports)
    {
        var captured = new List<string>();
        transports = captured;
        var listener = new MeterListener
        {
            InstrumentPublished = (instrument, meterListener) =>
            {
                if (instrument.Meter.Name == PortiaTelemetry.SourceName &&
                    instrument.Name == "portia.request.delivery.count")
                {
                    meterListener.EnableMeasurementEvents(instrument);
                }
            }
        };
        listener.SetMeasurementEventCallback<long>((_, _, tags, _) =>
        {
            var values = tags.ToArray();

            if (Equals(values[2].Value, "lost"))
                captured.Add((string)values[1].Value!);
        });
        listener.Start();
        return listener;
    }

    sealed class CountingScheduledValidator : IScheduledRequestActorValidator
    {
        public int Calls { get; private set; }

        public ValueTask<Result<ClaimsPrincipal>> ValidateAsync(
            string route,
            string subject,
            string issuer,
            CancellationToken ct = default
        )
        {
            Calls++;
            return ValueTask.FromResult(Result<ClaimsPrincipal>.Success(RequestActor.System));
        }
    }

    sealed class ScriptedScheduleClient(IReadOnlyList<ReadOnlyMemory<byte>> payloads) : IScheduleClient
    {
        public Task<ScheduleSubscription> SubscribeAsync(string selector, CancellationToken ct = default) =>
            Task.FromResult(new ScheduleSubscription(selector,
                Notifications(selector, ct), _ => ValueTask.CompletedTask, Task.CompletedTask));

        public Task<string?> CreateAsync(
            string route,
            string cron,
            ScheduleDeliveryMode mode,
            ReadOnlyMemory<byte> payload,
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
            foreach (var payload in payloads)
            {
                ct.ThrowIfCancellationRequested();
                yield return new ScheduleNotification(route, payload);
                await Task.Yield();
            }
        }
    }

}
