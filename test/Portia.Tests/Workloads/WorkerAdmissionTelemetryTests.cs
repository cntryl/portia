using System.Collections.Concurrent;
using System.Diagnostics.Metrics;

namespace Cntryl.Portia;

/// <summary>Admission metrics name what passes wait for and report the worker's current limit.</summary>
public sealed class WorkerAdmissionTelemetryTests
{
    /// <summary>A wait names the saturated dependency, or the worker when its own limit is the obstacle.</summary>
    /// <param name="workerIsFull">Whether the worker's own limit, rather than one dependency, holds the pass.</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ShouldNameWhatPassWaitedForGivenSaturation(bool workerIsFull)
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        // Metrics reach every listener in the process, so both names must be this test's own.
        var dependency = $"measured-{workerIsFull}";
        var idle = $"idle-{workerIsFull}";
        var gate = new WorkerAdmission(workerIsFull ? 1 : 8, new ManualTestClock(),
            [new CapacityClassifier(static (_, _) => null, PoolSize: 1, Dependency: dependency)]);
        var waits = new ConcurrentQueue<string?>();
        using var listener = Listen("portia.admission.queue.duration");
        listener.SetMeasurementEventCallback<double>((_, _, tags, _) => waits.Enqueue((string?)Assert.Single(tags.ToArray(),
            static tag => tag.Key == "portia.dependency").Value));
        listener.Start();
        var held = await gate.EnterAsync(workerIsFull ? [] : [dependency], false, ct);
        var waiting = gate.EnterAsync([idle, dependency], false, ct);

        // Act
        held.Dispose();
        (await waiting.WaitAsync(TimeSpan.FromSeconds(5), ct)).Dispose();

        // Assert
        Assert.Contains(workerIsFull ? "worker" : dependency, waits);
        Assert.DoesNotContain(workerIsFull ? dependency : idle, waits);
    }

    /// <summary>Each pressure sample publishes the target, the maximum, and whether memory has paused admission.</summary>
    [Fact]
    public void ShouldPublishWorkerLimitGivenEachPressureSample()
    {
        // Arrange
        var gate = new WorkerAdmission(8, new ManualTestClock());
        var thread = Environment.CurrentManagedThreadId;
        var values = new List<(string Name, long Value)>();
        using var listener = Listen("portia.admission.target", "portia.admission.maximum", "portia.admission.memory_paused");
        listener.SetMeasurementEventCallback<long>((instrument, value, _, _) =>
        {
            // Samples publish on the sampling thread, which separates this gate from other tests' workers.
            if (Environment.CurrentManagedThreadId == thread)
                values.Add((instrument.Name, value));
        });
        listener.Start();

        // Act
        gate.ObserveHostPressure(new WorkerHostPressureSample(2, 400, 512, false, false));
        gate.ObserveHostPressure(new WorkerHostPressureSample(2, 1, 512, true, false));
        gate.ObserveHostPressure(new WorkerHostPressureSample(2, 400, 512, false, false));
        gate.ObserveHostPressure(new WorkerHostPressureSample(2, 400, 512, false, false));

        // Assert
        Assert.Equal(
        [
            ("portia.admission.target", 8), ("portia.admission.maximum", 8), ("portia.admission.memory_paused", 0),
            ("portia.admission.target", 0), ("portia.admission.maximum", 8), ("portia.admission.memory_paused", 1),
            ("portia.admission.target", 0), ("portia.admission.maximum", 8), ("portia.admission.memory_paused", 1),
            ("portia.admission.target", 1), ("portia.admission.maximum", 8), ("portia.admission.memory_paused", 0)
        ], values);
    }

    /// <summary>Queue time is recorded in seconds, so it needs boundaries below the default's first bucket.</summary>
    [Fact]
    public void ShouldAdviseSecondsBucketsGivenQueueDuration()
    {
        // Arrange
        Histogram<double>? published = null;
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, _) =>
        {
            if (instrument is Histogram<double> { Name: "portia.admission.queue.duration" } histogram)
                published = histogram;
        };
        AdmissionMetrics.Record("advice-probe");

        // Act
        listener.Start();

        // Assert
        Assert.Equal(PortiaTelemetry.LatencyBuckets.HistogramBucketBoundaries, published?.Advice?.HistogramBucketBoundaries);
    }

    static MeterListener Listen(params string[] names) => new()
    {
        InstrumentPublished = (instrument, meter) =>
        {
            if (instrument.Meter.Name == PortiaTelemetry.SourceName && names.Contains(instrument.Name))
                meter.EnableMeasurementEvents(instrument);
        }
    };
}
