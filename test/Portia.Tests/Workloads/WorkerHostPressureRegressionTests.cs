using Microsoft.Extensions.Logging;

namespace Cntryl.Portia;

/// <summary>Exercises container memory accounting and its effect on worker admission.</summary>
public sealed class WorkerHostPressureRegressionTests
{
    const long MiB = 1024 * 1024;

    /// <summary>Clean active filesystem pages can be reclaimed even if inactive cache is empty.</summary>
    /// <param name="legacy">Whether to read cgroup v1 instead of v2 counters.</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ShouldAdmitScheduleGivenCleanActiveFileCacheNearLimit(bool legacy)
    {
        // Arrange
        using var container = new MemoryCounters(512, 491, legacy: legacy);
        container.WriteStats(321, 170, active: 170);
        var sampler = new RuntimeWorkerHostPressureSampler(
            () => RuntimeWorkerHostPressureSampler.ReadContainerMemory([container.Paths]),
            static () => (1, 1), static () => false);
        var gate = new WorkerAdmission(2, new ManualTestClock());
        IScheduledRequestAdmission schedules = gate;

        // Act
        var sample = sampler.Sample();
        gate.ObserveHostPressure(sample);
        using var firing = await schedules.EnterScheduleAsync(TestContext.Current.CancellationToken);
        var status = gate.ObserveWorker();

        // Assert
        Assert.Equal(191 * MiB, sample.AvailableMemoryBytes);
        Assert.Equal(512 * MiB, sample.MemoryLimitBytes);
        Assert.False(sample.MemoryPressure);
        Assert.Equal(2, status.Target);
        Assert.NotNull(firing);
    }

    /// <summary>Shared memory and file pages that cannot be reclaimed immediately stay charged.</summary>
    /// <param name="shared">Shared-memory charges in MiB.</param>
    /// <param name="dirty">Dirty filesystem pages in MiB.</param>
    /// <param name="writeback">Filesystem pages being written in MiB.</param>
    /// <param name="active">Filesystem pages on the active reclaim list in MiB.</param>
    [Theory]
    [InlineData(170, 0, 0, 0)]
    [InlineData(0, 170, 0, 170)]
    [InlineData(0, 0, 170, 170)]
    [InlineData(0, 0, 0, 0)]
    public void ShouldSerializeGivenFilePagesCannotBeReclaimed(int shared, int dirty, int writeback, int active)
    {
        // Arrange
        using var container = new MemoryCounters(512, 491);
        container.WriteStats(321, 170, active, shared, dirty, writeback);
        var sampler = new RuntimeWorkerHostPressureSampler(
            () => RuntimeWorkerHostPressureSampler.ReadContainerMemory([container.Paths]));
        var gate = new WorkerAdmission(2, new ManualTestClock());

        // Act
        var sample = sampler.Sample();
        gate.ObserveHostPressure(sample);
        var status = gate.ObserveWorker();

        // Assert
        Assert.Equal(21 * MiB, sample.AvailableMemoryBytes);
        Assert.True(sample.MemoryPressure);
        Assert.Equal(1, status.Target);
        Assert.Equal("host_memory_critical", status.Reason);
    }

    /// <summary>The tightest hierarchy limit wins after accounting for its own page cache.</summary>
    [Fact]
    public void ShouldRespectAncestorHeadroomGivenLeafHasMoreReclaimableCache()
    {
        // Arrange
        using var leaf = new MemoryCounters(512, 491);
        using var parent = new MemoryCounters(1024, 1017);
        leaf.WriteStats(321, 170, active: 170);
        parent.WriteStats(847, 170, active: 170);

        // Act
        var memory = RuntimeWorkerHostPressureSampler.ReadContainerMemory([leaf.Paths, parent.Paths]);

        // Assert
        Assert.Equal((1024 * MiB, 847 * MiB), memory);
    }

    /// <summary>Missing or unusable statistics fall back to the charged usage.</summary>
    /// <param name="stat">The invalid statistic, or null for a missing file.</param>
    [Theory]
    [InlineData(null)]
    [InlineData("file -1")]
    [InlineData("file 1073741824")]
    public void ShouldKeepChargedUsageGivenNoTrustworthyCacheStatistics(string? stat)
    {
        // Arrange
        using var container = new MemoryCounters(512, 491);

        if (stat is not null)
        {
            container.WriteStatText(FormattableString.Invariant($"""
                anon {321 * MiB}
                {stat}
                shmem 0
                file_dirty 0
                file_writeback 0
                active_file {170 * MiB}
                inactive_file 0
                """));
        }

        // Act
        var memory = RuntimeWorkerHostPressureSampler.ReadContainerMemory([container.Paths]);

        // Assert
        Assert.Equal((512 * MiB, 491 * MiB), memory);
    }

    /// <summary>Retain low-headroom protection for actual non-file memory growth.</summary>
    [Fact]
    public void ShouldReduceThenPauseGivenNonFileMemoryGrows()
    {
        // Arrange
        using var container = new MemoryCounters(512, 491);
        container.WriteStats(401, 90, active: 90);
        var sampler = new RuntimeWorkerHostPressureSampler(
            () => RuntimeWorkerHostPressureSampler.ReadContainerMemory([container.Paths]),
            static () => (1, 1), static () => false);
        var gate = new WorkerAdmission(2, new ManualTestClock());

        // Act
        gate.ObserveHostPressure(sampler.Sample());
        var healthy = gate.ObserveWorker();
        container.WriteUsage(501);
        container.WriteStats(421, 80, active: 80);
        gate.ObserveHostPressure(sampler.Sample());
        gate.ObserveHostPressure(sampler.Sample());
        var reduced = gate.ObserveWorker();
        container.WriteUsage(509);
        container.WriteStats(506, 3, active: 3);
        gate.ObserveHostPressure(sampler.Sample());
        var paused = gate.ObserveWorker();

        // Assert
        Assert.Equal(2, healthy.Target);
        Assert.Equal(1, reduced.Target);
        Assert.StartsWith("host_memory", reduced.Reason);
        Assert.Equal(0, paused.Target);
        Assert.Equal("host_memory_emergency", paused.Reason);
    }

    /// <summary>A worker logs pressure at its admission floor and on entry into a full pause.</summary>
    [Fact]
    public async Task ShouldLogRestrictedAdmissionGivenMeasuredPressureTransitions()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var clock = new ManualTestClock();
        var gate = new WorkerAdmission(2, clock);
        var logger = new CapturingLogger();
        var moderate = new WorkerHostPressureSample(2, 96, 512, true, false);
        var critical = new WorkerHostPressureSample(2, 5, 512, true, false);
        var sampler = new SampleSequence([moderate, moderate, moderate, moderate, critical, critical]);
        var loop = new HostPressureMonitor(gate, sampler, clock, logger, new HostMemoryReclaimer(clock, static () => { }))
            .RunAsync(lifetime.Token);

        // Act
        try
        {
            for (var index = 0; index < 5; index++)
                clock.Advance(await clock.WaitForDelayAsync(ct));

            _ = await clock.WaitForDelayAsync(ct);
        }
        finally
        {
            await lifetime.CancelAsync();
            _ = await Record.ExceptionAsync(() => loop);
        }

        // Assert
        Assert.Collection(logger.Entries.Where(entry => entry.Level == LogLevel.Warning),
            entry => AssertPressure(entry.Level, entry.Message, "host_memory", 96),
            entry => AssertPressure(entry.Level, entry.Message, "host_memory_emergency", 5));
    }

    /// <summary>Sustained pressure needs current evidence before direct schedules are shed indefinitely.</summary>
    [Fact]
    public async Task ShouldAdmitScheduleGivenModeratePressureSamplesGoMissing()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var gate = new WorkerAdmission(2, new ManualTestClock());
        IScheduledRequestAdmission schedules = gate;
        var moderate = new WorkerHostPressureSample(2, 96, 512, true, false);
        gate.ObserveHostPressure(moderate);
        gate.ObserveHostPressure(moderate);

        // Act
        for (var index = 0; index < 29; index++)
            gate.ObserveMissingSample();

        var skipped = await schedules.EnterScheduleAsync(ct);
        gate.ObserveMissingSample();
        using var firing = await schedules.EnterScheduleAsync(ct);
        var status = gate.ObserveWorker();

        // Assert
        Assert.Null(skipped);
        Assert.NotNull(firing);
        Assert.Equal(1, status.Target);
        Assert.Equal(1, status.InFlight);
        Assert.Equal("host_pressure_unknown", status.Reason);
    }

    /// <summary>A missing sample breaks the streak required to establish sustained pressure.</summary>
    [Fact]
    public void ShouldKeepNormalAdmissionGivenPressureReadingsSeparatedByAnOutage()
    {
        // Arrange
        var gate = new WorkerAdmission(2, new ManualTestClock());
        var moderate = new WorkerHostPressureSample(2, 96, 512, true, false);
        gate.ObserveHostPressure(moderate);

        // Act
        gate.ObserveMissingSample();
        gate.ObserveHostPressure(moderate);
        var status = gate.ObserveWorker();

        // Assert
        Assert.Equal(2, status.Target);
        Assert.Equal("configured", status.Reason);
    }

    /// <summary>A failed warning sink cannot cause a sampler outage to stop the worker.</summary>
    [Fact]
    public async Task ShouldResumeHostSamplingGivenItsWarningSinkThrows()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var clock = new ManualTestClock();
        var gate = new WorkerAdmission(2, clock);
        var monitor = new HostPressureMonitor(gate, new RecoveringSampler(), clock, new ThrowingLogger());
        var loop = monitor.RunAsync(lifetime.Token);

        // Act
        bool continued;

        try
        {
            clock.Advance(await clock.WaitForDelayAsync(ct));
            var next = clock.WaitForDelayAsync(lifetime.Token);
            continued = await Task.WhenAny(next, loop) == next;

            if (continued)
            {
                clock.Advance(await next);
                _ = await clock.WaitForDelayAsync(ct);
            }
        }
        finally
        {
            await lifetime.CancelAsync();
            _ = await Record.ExceptionAsync(() => loop);
        }

        // Assert
        Assert.True(continued);
        Assert.Equal(1, gate.ObserveWorker().Target);
    }

    static void AssertPressure(LogLevel level, string message, string reason, int available)
    {
        Assert.Equal(LogLevel.Warning, level);
        Assert.Contains(reason, message, StringComparison.Ordinal);
        Assert.Contains(FormattableString.Invariant($"{available} of 512 bytes"), message, StringComparison.Ordinal);
    }

    sealed class SampleSequence(IEnumerable<WorkerHostPressureSample> samples) : IWorkerHostPressureSampler
    {
        readonly Queue<WorkerHostPressureSample> _samples = new(samples);

        public WorkerHostPressureSample Sample() => _samples.Dequeue();
    }

    sealed class RecoveringSampler : IWorkerHostPressureSampler
    {
        int _calls;

        public WorkerHostPressureSample Sample() => _calls++ == 0
            ? throw new IOException("sample unavailable")
            : new WorkerHostPressureSample(2, 16, 512, true, false);
    }

    sealed class ThrowingLogger : ILogger
    {
        public bool IsEnabled(LogLevel logLevel) => true;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter
        ) => throw new IOException("warning sink unavailable");
    }

    sealed class MemoryCounters : IDisposable
    {
        readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("portia-memory-stat");
        readonly bool _legacy;

        internal MemoryCounters(int limit, int usage, bool legacy = false)
        {
            _legacy = legacy;
            Paths = (Path.Combine(_root.FullName, legacy ? "memory.usage_in_bytes" : "memory.current"),
                Path.Combine(_root.FullName, legacy ? "memory.limit_in_bytes" : "memory.max"));
            File.WriteAllText(Paths.Limit, FormattableString.Invariant($"{limit * MiB}"));
            WriteUsage(usage);
        }

        internal (string Usage, string Limit) Paths { get; }

        internal void WriteUsage(int usage) => File.WriteAllText(Paths.Usage, FormattableString.Invariant($"{usage * MiB}"));

        internal void WriteStatText(string text) => File.WriteAllText(Path.Combine(_root.FullName, "memory.stat"), text);

        internal void WriteStats(int anonymous, int file, int active, int shared = 0, int dirty = 0, int writeback = 0) =>
            WriteStatText(_legacy
                ? FormattableString.Invariant($"""
                    total_rss {anonymous * MiB}
                    total_cache {file * MiB}
                    total_shmem {shared * MiB}
                    total_dirty {dirty * MiB}
                    total_writeback {writeback * MiB}
                    total_active_file {active * MiB}
                    total_inactive_file 0
                    """)
                : FormattableString.Invariant($"""
                    anon {anonymous * MiB}
                    file {file * MiB}
                    shmem {shared * MiB}
                    file_dirty {dirty * MiB}
                    file_writeback {writeback * MiB}
                    active_file {active * MiB}
                    inactive_file 0
                    """));

        public void Dispose() => _root.Delete(recursive: true);
    }
}
