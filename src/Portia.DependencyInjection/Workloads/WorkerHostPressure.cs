using System.Globalization;
using System.IO;

namespace Cntryl.Portia;

/// <summary>Samples host resources used to size and adjust local workload admission.</summary>
public interface IWorkerHostPressureSampler
{
    /// <summary>Gets one current sample of processor capacity, memory headroom, and thread pool pressure.</summary>
    WorkerHostPressureSample Sample();
}

/// <summary>A point-in-time view of host capacity and pressure.</summary>
public readonly struct WorkerHostPressureSample
{
    /// <summary>Creates a host capacity sample.</summary>
    /// <param name="availableProcessorCount">The processor count visible to this process.</param>
    /// <param name="availableMemoryBytes">Estimated memory headroom available to this process.</param>
    /// <param name="memoryLimitBytes">The memory limit visible to the garbage collector, or zero when unknown.</param>
    /// <param name="memoryPressure">Whether the host is near its memory load threshold.</param>
    /// <param name="threadPoolStarved">Whether queued work lacks available worker threads.</param>
    public WorkerHostPressureSample(
        int availableProcessorCount,
        long availableMemoryBytes,
        long memoryLimitBytes,
        bool memoryPressure,
        bool threadPoolStarved
    ) : this(availableProcessorCount, availableMemoryBytes, memoryLimitBytes, memoryPressure,
        threadPoolStarved, cpuThrottled: false)
    {
    }

    internal WorkerHostPressureSample(
        int availableProcessorCount,
        long availableMemoryBytes,
        long memoryLimitBytes,
        bool memoryPressure,
        bool threadPoolStarved,
        bool cpuThrottled,
        bool? trustedMemoryHeadroom = null,
        long? rawMemoryUsageBytes = null
    )
    {
        AvailableProcessorCount = availableProcessorCount;
        AvailableMemoryBytes = availableMemoryBytes;
        MemoryLimitBytes = memoryLimitBytes;
        MemoryPressure = memoryPressure;
        ThreadPoolStarved = threadPoolStarved;
        CpuThrottled = cpuThrottled;
        TrustedMemoryHeadroom = trustedMemoryHeadroom ?? memoryLimitBytes > 0;
        RawMemoryUsageBytes = rawMemoryUsageBytes;
    }

    /// <summary>Gets the processor count visible to this process.</summary>
    public int AvailableProcessorCount { get; }

    /// <summary>Gets estimated memory headroom available to this process.</summary>
    public long AvailableMemoryBytes { get; }

    /// <summary>Gets the memory limit visible to the garbage collector, or zero when unknown.</summary>
    public long MemoryLimitBytes { get; }

    /// <summary>Gets whether the host is near its memory load threshold.</summary>
    public bool MemoryPressure { get; }

    /// <summary>Gets whether queued work lacks available worker threads.</summary>
    public bool ThreadPoolStarved { get; }

    internal bool CpuThrottled { get; }
    internal bool TrustedMemoryHeadroom { get; }
    internal long? RawMemoryUsageBytes { get; }

    internal long EmergencyReserve => Math.Max(1L, Math.Min(8L * 1024 * 1024, MemoryLimitBytes / 50));

    internal bool MemoryLow => MemoryPressure || MemoryLimitBytes > 0 && AvailableMemoryBytes <= MemoryLimitBytes / 5;

    internal bool MemoryEmergency => TrustedMemoryHeadroom && AvailableMemoryBytes <= EmergencyReserve;

    internal int ProcessorCeiling(int ceiling) => (int)Math.Min(ceiling, Math.Max(1, AvailableProcessorCount) * 2L);

    internal WorkerHostPressureSample IncludeCpuThrottling(bool throttled) => !throttled || CpuThrottled ? this :
        new WorkerHostPressureSample(AvailableProcessorCount, AvailableMemoryBytes, MemoryLimitBytes, MemoryPressure,
            ThreadPoolStarved, cpuThrottled: true, TrustedMemoryHeadroom, RawMemoryUsageBytes);

    internal int RecommendedConcurrency(int ceiling)
    {
        var memoryTarget = MemoryLimitBytes <= 0
            ? ceiling
            : Math.Max(1, (int)Math.Min(ceiling, AvailableMemoryBytes / (128L * 1024 * 1024)));
        return Math.Min(ProcessorCeiling(ceiling), memoryTarget);
    }

    internal string? PressureReason => CpuThrottled
        ? "cpu_throttling"
        : MemoryLow && ThreadPoolStarved
            ? "memory_and_thread_pool"
            : MemoryLow
                ? "memory"
                : ThreadPoolStarved
                    ? "thread_pool_starvation"
                    : null;
}

sealed class RuntimeWorkerHostPressureSampler(
    Func<(long Limit, long InUse)>? sampleContainer = null,
    Func<(long Quota, long Period)>? sampleCpu = null,
    Func<bool>? sampleCpuThrottling = null,
    Func<IReadOnlyDictionary<string, long>>? sampleCpuStats = null)
    : IWorkerHostPressureSampler
{
    static readonly Lazy<(string Usage, string Limit)[]> ContainerCounters = new(FindContainerCounters);
    static readonly Lazy<(string Path, string Field)[]> CpuStatCounters = new(FindCpuStatCounters);
    readonly Lock _cpuStatsGate = new();
    readonly Dictionary<string, long> _lastThrottledValues = [];

    public WorkerHostPressureSample Sample()
    {
        var memory = GC.GetGCMemoryInfo();
        var limit = Math.Max(0, memory.TotalAvailableMemoryBytes);
        var load = Math.Clamp(memory.MemoryLoadBytes, 0, limit);
        var available = Math.Max(0, limit - load);
        var memoryPressure = limit > 0 &&
                             ((memory.HighMemoryLoadThresholdBytes > 0 && load >= memory.HighMemoryLoadThresholdBytes) ||
                              available <= limit / 5);
        var container = sampleContainer is null
            ? ReadContainerMemoryUsage(ContainerCounters.Value)
            : FromEstimate(sampleContainer());

        if (container.Limit > 0)
        {
            limit = container.Limit;
            available = Math.Max(0, limit - container.InUse);
            var heapBudget = memory.TotalAvailableMemoryBytes;
            memoryPressure = available <= limit / 5 ||
                             (heapBudget > 0 && GC.GetTotalMemory(forceFullCollection: false) >= heapBudget - heapBudget / 5);
        }

        var cpu = sampleCpu is null ? HostResourceCapacity.ReadCpuQuota() : sampleCpu();
        var availableProcessorCount = HostResourceCapacity.EffectiveProcessorCount(
            Environment.ProcessorCount, cpu.Quota, cpu.Period);

        var cpuThrottled = sampleCpuThrottling is null
            ? ReadContainerCpuThrottling()
            : sampleCpuThrottling();

        ThreadPool.GetAvailableThreads(out var availableWorkers, out _);
        var queued = ThreadPool.PendingWorkItemCount;
        var threadPoolStarved = queued > 0 &&
                                (availableWorkers == 0 || queued >= Math.Max(8L, ThreadPool.ThreadCount * 2L));

        return new WorkerHostPressureSample(availableProcessorCount, available, limit, memoryPressure,
            threadPoolStarved, cpuThrottled, container.Limit > 0, container.Raw);

        static (long Limit, long InUse, long? Raw) FromEstimate((long Limit, long InUse) value) =>
            (value.Limit, value.InUse, null);
    }

    bool ReadContainerCpuThrottling()
    {
        IReadOnlyDictionary<string, long> stats;

        if (sampleCpuStats is not null)
        {
            stats = sampleCpuStats();
        }
        else
        {
            var actual = new Dictionary<string, long>(StringComparer.Ordinal);

            foreach (var (path, field) in CpuStatCounters.Value)
            {
                try
                {
                    foreach (var line in File.ReadLines(path))
                    {
                        var fields = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);

                        if (fields.Length == 2 &&
                            fields[0].Equals(field, StringComparison.Ordinal) &&
                            long.TryParse(fields[1], CultureInfo.InvariantCulture, out var value) &&
                            value >= 0)
                        {
                            actual[$"{path}:{field}"] = value;
                            break;
                        }
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // Hosts can remove a group or restrict counters. The host processor sample remains available.
                }
            }

            stats = actual;
        }

        lock (_cpuStatsGate)
        {
            var increased = false;

            foreach (var (counter, value) in stats)
            {
                if (!_lastThrottledValues.TryGetValue(counter, out var previous))
                {
                    _lastThrottledValues.Add(counter, value);
                    continue;
                }

                if (value > previous)
                    increased = true;

                _lastThrottledValues[counter] = value;
            }

            return increased;
        }
    }

    static (string Path, string Field)[] FindCpuStatCounters()
    {
        if (!OperatingSystem.IsLinux())
            return [];

        var counters = new HashSet<(string Path, string Field)>();

        try
        {
            foreach (var line in File.ReadLines("/proc/self/cgroup"))
            {
                var fields = line.Split(':', 3);

                if (fields.Length != 3)
                    continue;

                if (fields[1].Length == 0)
                {
                    AddCpuStatCounters("/sys/fs/cgroup", fields[2], "throttled_usec", counters);
                }
                else if (fields[1].Split(',').Contains("cpu"))
                {
                    foreach (var root in new[] { "/sys/fs/cgroup/cpu,cpuacct", "/sys/fs/cgroup/cpuacct,cpu",
                                 "/sys/fs/cgroup/cpu" })
                    {
                        AddCpuStatCounters(root, fields[2], "throttled_time", counters);
                    }
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Hosts can use no cgroup hierarchy or restrict process cgroup data.
        }

        return [.. counters];
    }

    static void AddCpuStatCounters(
        string root,
        string group,
        string field,
        HashSet<(string Path, string Field)> counters
    )
    {
        var directory = Path.GetFullPath(Path.Combine(root, group.TrimStart('/')));

        while (directory.Length >= root.Length)
        {
            var path = Path.Combine(directory, "cpu.stat");

            if (File.Exists(path))
                counters.Add((path, field));

            if (directory == root)
                break;

            var parent = Path.GetDirectoryName(directory);

            if (parent is null)
                break;

            directory = parent;
        }
    }

    internal static (long Limit, long InUse) ReadContainerMemory(IEnumerable<(string Usage, string Limit)> counters)
    {
        var usage = ReadContainerMemoryUsage(counters);
        return (usage.Limit, usage.InUse);
    }

    static (long Limit, long InUse, long? Raw) ReadContainerMemoryUsage(IEnumerable<(string Usage, string Limit)> counters)
    {
        (long Limit, long InUse, long? Raw) tightest = default;

        foreach (var (usagePath, limitPath) in counters)
        {
            try
            {
                // "max" on cgroup v2 and LONG_MAX rounded to a page on v1 mean unlimited.
                if (!long.TryParse(File.ReadAllText(limitPath), CultureInfo.InvariantCulture, out var limit) ||
                    limit <= 0 || limit > long.MaxValue / 2 ||
                    !long.TryParse(File.ReadAllText(usagePath), CultureInfo.InvariantCulture, out var usage) ||
                    usage < 0)
                {
                    continue;
                }

                var inUse = usage - ReadReclaimableFileCache(usagePath, usage);

                if (tightest.Limit == 0 || limit - inUse < tightest.Limit - tightest.InUse)
                    tightest = (limit, inUse, usage);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Hosts can remove a group or restrict its counters. The GC sample remains available.
            }
        }

        return tightest;
    }

    static long ReadReclaimableFileCache(string usagePath, long usage)
    {
        var legacy = Path.GetFileName(usagePath) == "memory.usage_in_bytes";
        Span<long> readings = stackalloc long[(int)MemoryStat.Count];
        readings.Fill(-1);

        try
        {
            foreach (var line in File.ReadLines(Path.ChangeExtension(usagePath, "stat")))
            {
                var separator = line.IndexOf(' ');

                if (separator <= 0)
                    continue;

                var name = line.AsSpan(0, separator);

                if (legacy)
                {
                    // The usage includes descendants. Use the same scope for v1 statistics.
                    if (!name.StartsWith("total_", StringComparison.Ordinal))
                        continue;

                    name = name["total_".Length..];
                }

                var counter = name switch
                {
                    "anon" or "rss" => MemoryStat.Anonymous,
                    "file" or "cache" => MemoryStat.File,
                    "shmem" => MemoryStat.Shared,
                    "file_dirty" or "dirty" => MemoryStat.Dirty,
                    "file_writeback" or "writeback" => MemoryStat.Writeback,
                    "active_file" => MemoryStat.Active,
                    "inactive_file" => MemoryStat.Inactive,
                    _ => MemoryStat.Count
                };

                if (counter == MemoryStat.Count)
                    continue;

                ref var reading = ref readings[(int)counter];

                if (reading >= 0 ||
                    !long.TryParse(line.AsSpan(separator + 1), CultureInfo.InvariantCulture, out reading) || reading < 0)
                {
                    return 0;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A valid usage and limit can still guard admission when these statistics are unavailable.
            return 0;
        }

        foreach (var reading in readings)
        {
            if (reading < 0)
                return 0;
        }

        var file = readings[(int)MemoryStat.File];

        if (file > usage)
            return 0;

        // File charges include tmpfs and shared memory. Credit only disk-backed pages on a reclaim list
        // and leave dirty/writeback pages charged. Bound the estimate by this group's measured usage.
        var diskBacked = Math.Max(0, file - readings[(int)MemoryStat.Shared]);
        var active = Math.Min(diskBacked, readings[(int)MemoryStat.Active]);
        var onReclaimLists = active + Math.Min(diskBacked - active, readings[(int)MemoryStat.Inactive]);
        var clean = Math.Max(0, onReclaimLists - readings[(int)MemoryStat.Dirty]);
        clean = Math.Max(0, clean - readings[(int)MemoryStat.Writeback]);
        return Math.Min(clean, Math.Max(0, usage - readings[(int)MemoryStat.Anonymous]));
    }

    enum MemoryStat
    {
        Anonymous,
        File,
        Shared,
        Dirty,
        Writeback,
        Active,
        Inactive,
        Count
    }

    static (string Usage, string Limit)[] FindContainerCounters()
    {
        if (!OperatingSystem.IsLinux())
            return [];

        var counters = new HashSet<(string Usage, string Limit)>();

        try
        {
            foreach (var line in File.ReadLines("/proc/self/cgroup"))
            {
                var fields = line.Split(':', 3);

                if (fields.Length != 3)
                    continue;

                if (fields[1].Length == 0)
                {
                    AddCounters("/sys/fs/cgroup", fields[2], "memory.current", "memory.max");
                }
                else if (fields[1].Split(',').Contains("memory", StringComparer.Ordinal))
                {
                    AddCounters("/sys/fs/cgroup/memory", fields[2], "memory.usage_in_bytes", "memory.limit_in_bytes");
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The process can still use the runtime sample when no Linux counters are accessible.
        }

        return [.. counters];

        void AddCounters(string root, string group, string usage, string limit)
        {
            var path = Path.GetFullPath(Path.Combine(root, group.TrimStart('/')));

            while (path.Length > root.Length && path.StartsWith(root + '/', StringComparison.Ordinal))
            {
                Add(path);
                path = Path.GetDirectoryName(path)!;
            }

            Add(root);

            void Add(string directory)
            {
                var files = (Path.Combine(directory, usage), Path.Combine(directory, limit));

                if (File.Exists(files.Item1) && File.Exists(files.Item2))
                    _ = counters.Add(files);
            }
        }
    }
}
