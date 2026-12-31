using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace Cntryl.Portia;

/// <summary>End-to-end trace-budget and cardinality regressions.</summary>
[Collection(TelemetryTestGroup.Name)]
public sealed class ObservabilityContractTests
{
    /// <summary>The meter publishes the exact version-two instrument names and semantic units.</summary>
    [Fact]
    public void ShouldPublishExactMetricContractGivenInstrumentedPortia()
    {
        // Arrange
        var units = new ConcurrentDictionary<string, string?>();
        var expected = new (string Name, string? Unit)[]
        {
            ("portia.aggregate.event.count", "{event}"),
            ("portia.aggregate.operation.duration", "s"),
            ("portia.authorization.duration", "s"),
            ("portia.event_store.event.count", "{event}"),
            ("portia.event_store.operation.duration", "s"),
            ("portia.fleet.assignment.active", "{assignment}"),
            ("portia.fleet.lease.active", "{lease}"),
            ("portia.fleet.lease.event", "{event}"),
            ("portia.guard.duration", "s"),
            ("portia.processor.batch.duration", "s"),
            ("portia.processor.event.count", "{event}"),
            ("portia.processor.lag", "s"),
            ("portia.read_cache.operation", "{operation}"),
            ("portia.request.active", "{request}"),
            ("portia.request.delivery.count", "{delivery}"),
            ("portia.request.duration", "s"),
            ("portia.schedule.firing.count", "{firing}"),
            ("portia.schedule.last_success.time", "s"),
            ("portia.tenant_directory.active.count", "{tenant}"),
            ("portia.tenant_directory.event.count", "{event}"),
            ("portia.tenant_directory.operation.duration", "s"),
            ("portia.transport.operation.duration", "s"),
            ("portia.transport.trace_context.invalid", "{request}"),
            ("portia.worker.failure", "{failure}"),
            ("portia.worker.restart", "{restart}"),
            ("portia.workload.active", "{workload}"),
            ("portia.workload.ready", "{workload}")
        };
        var optional = new (string Name, string? Unit)[]
        {
            ("portia.admission.decision", "{decision}"),
            ("portia.admission.maximum", "{pass}"),
            ("portia.admission.memory_paused", null),
            ("portia.admission.queue.duration", "s"),
            ("portia.admission.target", "{pass}"),
            ("portia.worker.memory.cgroup.usage", "By"),
            ("portia.worker.memory.headroom", "By"),
            ("portia.worker.memory.limit", "By"),
            ("portia.worker.memory.reclaim.duration", "s"),
            ("portia.worker.memory.reclaim.headroom", "By")
        };
        var allKnown = expected.Concat(optional).ToArray();
        using var listener = new MeterListener
        {
            InstrumentPublished = (instrument, _) =>
            {
                if (instrument.Meter.Name == PortiaTelemetry.SourceName)
                {
                    units[instrument.Name] = instrument.Unit;
                }
            }
        };
        listener.Start();

        // Act
        _ = PortiaTelemetry.Meter;

        // Assert
        var actual = units.OrderBy(item => item.Key).Select(item => (item.Key, item.Value)).ToArray();
        Assert.Equal(expected, actual.Where(item => !optional.Any(metric => metric.Name == item.Key)));
        Assert.All(actual, item => Assert.Contains((item.Key, item.Value), allKnown));
    }

    /// <summary>A skipped or lost firing does not replace a schedule's last successful run.</summary>
    [Fact]
    public void ShouldPreserveLastSuccessMetricGivenLaterSkippedAndLostFirings()
    {
        // Arrange
        const string metric = "portia.schedule.last_success.time";
        const string request = "schedule-observability-test";
        var completed = DateTimeOffset.UnixEpoch.AddSeconds(123);
        var samples = new List<long>();
        using var listener = new MeterListener
        {
            InstrumentPublished = static (instrument, meter) =>
            {
                if (instrument.Meter.Name == PortiaTelemetry.SourceName && instrument.Name == metric)
                    meter.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((_, value, tags, _) =>
        {
            foreach (var tag in tags)
            {
                if (tag.Key == "portia.request.name" && Equals(tag.Value, request))
                    samples.Add(value);
            }
        });
        listener.Start();

        // Act
        PortiaTelemetry.RecordScheduleFiring(request, RequestDeliveryOutcome.Completed, "declared-1", completed);
        PortiaTelemetry.RecordScheduleFiring(request, RequestDeliveryOutcome.Skipped, "declared-1", completed.AddSeconds(10));
        PortiaTelemetry.RecordScheduleFiring(request, RequestDeliveryOutcome.Lost, "declared-1", completed.AddSeconds(20));

        // Assert
        Assert.Equal([123L], samples);
    }

    /// <summary>Local dispatch emits one static span and bounded request measurements.</summary>
    [Fact]
    public async Task ShouldEmitBoundedTelemetryGivenSuccessfulLocalDispatch()
    {
        // Arrange
        using var activityListener = ListenToActivities(out var activities);
        using var meterListener = ListenToMeasurements(out var measurements);
        using var host = TestRequestBus.Create();

        // Act
        _ = await host.Bus.SendAsync(new TelemetrySuccessAction(), RequestActor.System, ct: TestContext.Current.CancellationToken);

        // Assert
        var activity = Assert.Single(activities,
            item => item.GetTagItem("portia.request.name") as string == nameof(TelemetrySuccessAction));
        Assert.Equal(PortiaTelemetry.ExecuteActivityName, activity.DisplayName);
        Assert.DoesNotContain(activity.TagObjects, tag => tag.Key.Contains("id", StringComparison.OrdinalIgnoreCase));
        var duration = Assert.Single(measurements,
            item => item.Name == "portia.request.duration" &&
                    item.Tags.Any(tag => Equals(tag.Value, nameof(TelemetrySuccessAction))));
        Assert.Equal(["portia.request.name", "portia.transport.name", "portia.outcome"],
            duration.Tags.Select(tag => tag.Key));
    }

    /// <summary>
    ///     A stream denied at authorization reports the denial as its request outcome. The denial
    ///     leaves the method by throwing rather than by completing the enumeration, so it must not be
    ///     counted as an infrastructure fault alongside genuinely broken deliveries.
    /// </summary>
    [Fact]
    public async Task ShouldRecordDenialOutcomeGivenStreamRejectedByAuthorization()
    {
        // Arrange
        using var meterListener = ListenToMeasurements(out var measurements);

        // Act
        using var host = TestRequestBus.Create(permissionEvaluator: TestPermissionEvaluator.DenyAll());

        // Assert
        _ = await Assert.ThrowsAsync<RequestAuthorizationException>(async () =>
        {
            await foreach (var _ in host.Bus.StreamAsync(new TelemetryGuardedSequence(), RequestActor.Anonymous, ct: TestContext.Current.CancellationToken))
            {
            }
        });

        var duration = Assert.Single(measurements, item => item.Name == "portia.request.duration"
                                                           && item.Tags.Any(tag =>
                                                               Equals(tag.Value, nameof(TelemetryGuardedSequence))));
        Assert.Equal("forbidden", Assert.Single(duration.Tags, tag => tag.Key == "portia.outcome").Value);
    }

    /// <summary>Scheduled delivery starts a new trace linked to, rather than parented by, the scheduling trace.</summary>
    [Fact]
    public void ShouldLinkNewTraceGivenScheduledDeliveryContext()
    {
        // Arrange
        using var listener = ListenToActivities(out var activities);
        var propagated = new RequestTraceContext("00-4bf92f3577b34da6a3ce929d0e0e4736-00f067aa0ba902b7-01");

        // Act
        using (PortiaTelemetry.StartProcess("Scheduled",
                   new ScheduleInvocation("schedule://hidden") { MessagingSystem = "fitz" }, propagated))
        {
        }

        // Assert
        var activity = Assert.Single(activities,
            item => item.GetTagItem("portia.request.name") as string == "Scheduled");
        Assert.NotEqual(ActivityTraceId.CreateFromString("4bf92f3577b34da6a3ce929d0e0e4736"), activity.TraceId);
        Assert.Equal(ActivityTraceId.CreateFromString("4bf92f3577b34da6a3ce929d0e0e4736"),
            Assert.Single(activity.Links).Context.TraceId);
    }

    static ActivityListener ListenToActivities(out ConcurrentBag<Activity> activities)
    {
        var captured = new ConcurrentBag<Activity>();
        activities = captured;
        var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == PortiaTelemetry.SourceName,
            Sample = static (ref _) => ActivitySamplingResult.AllData,
            ActivityStopped = captured.Add
        };
        ActivitySource.AddActivityListener(listener);
        return listener;
    }

    static MeterListener ListenToMeasurements(out ConcurrentBag<Measurement> measurements)
    {
        var captured = new ConcurrentBag<Measurement>();
        measurements = captured;
        var listener = new MeterListener
        {
            InstrumentPublished = (instrument, meterListener) =>
            {
                if (instrument.Meter.Name == PortiaTelemetry.SourceName)
                    meterListener.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<double>((instrument, _, tags, _) =>
            captured.Add(new Measurement(instrument.Name, tags.ToArray())));
        listener.SetMeasurementEventCallback<long>((instrument, _, tags, _) =>
            captured.Add(new Measurement(instrument.Name, tags.ToArray())));
        listener.Start();
        return listener;
    }

    readonly record struct Measurement(string Name, KeyValuePair<string, object?>[] Tags);
}
