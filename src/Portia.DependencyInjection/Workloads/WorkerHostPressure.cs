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
    )
    {
        AvailableProcessorCount = availableProcessorCount;
        AvailableMemoryBytes = availableMemoryBytes;
        MemoryLimitBytes = memoryLimitBytes;
        MemoryPressure = memoryPressure;
        ThreadPoolStarved = threadPoolStarved;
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

    internal int RecommendedConcurrency(int ceiling)
    {
        var cpuTarget = Math.Max(1, AvailableProcessorCount) * 2L;
        var memoryTarget = MemoryLimitBytes <= 0
            ? ceiling
            : Math.Max(1, (int)Math.Min(ceiling, AvailableMemoryBytes / (128L * 1024 * 1024)));
        return (int)Math.Max(1, Math.Min(ceiling, Math.Min(cpuTarget, memoryTarget)));
    }

    internal string? PressureReason => MemoryPressure && ThreadPoolStarved
        ? "memory_and_thread_pool"
        : MemoryPressure
            ? "memory"
            : ThreadPoolStarved
                ? "thread_pool_starvation"
                : null;
}

sealed class RuntimeWorkerHostPressureSampler(Func<(long Limit, long InUse)>? sampleContainer = null)
    : IWorkerHostPressureSampler
{
    static readonly Lazy<(string Usage, string Limit)[]> ContainerCounters = new(FindContainerCounters);

    public WorkerHostPressureSample Sample()
    {
        var memory = GC.GetGCMemoryInfo();
        var limit = Math.Max(0, memory.TotalAvailableMemoryBytes);
        var load = Math.Clamp(memory.MemoryLoadBytes, 0, limit);
        var available = Math.Max(0, limit - load);
        var memoryPressure = limit > 0 &&
                             ((memory.HighMemoryLoadThresholdBytes > 0 && load >= memory.HighMemoryLoadThresholdBytes) ||
                              available <= limit / 5);
        var container = sampleContainer is null ? ReadContainerMemory() : sampleContainer();

        if (container.Limit > 0)
        {
            limit = container.Limit;
            available = Math.Max(0, limit - container.InUse);
            var heapBudget = memory.TotalAvailableMemoryBytes;
            memoryPressure = available <= limit / 5 ||
                             (heapBudget > 0 && GC.GetTotalMemory(forceFullCollection: false) >= heapBudget - heapBudget / 5);
        }

        ThreadPool.GetAvailableThreads(out var availableWorkers, out _);
        var queued = ThreadPool.PendingWorkItemCount;
        var threadPoolStarved = queued > 0 &&
                                (availableWorkers == 0 || queued >= Math.Max(8L, ThreadPool.ThreadCount * 2L));

        return new WorkerHostPressureSample(Environment.ProcessorCount, available, limit, memoryPressure,
            threadPoolStarved);
    }

    static (long Limit, long InUse) ReadContainerMemory()
    {
        (long Limit, long InUse) tightest = default;

        foreach (var (usagePath, limitPath) in ContainerCounters.Value)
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

                if (tightest.Limit == 0 || limit - usage < tightest.Limit - tightest.InUse)
                    tightest = (limit, usage);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Hosts can remove a group or restrict its counters. The GC sample remains available.
            }
        }

        return tightest;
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
