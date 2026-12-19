using System.Globalization;
using System.IO;

namespace Cntryl.Portia;

static class HostResourceCapacity
{
    static readonly Lazy<(string Quota, string Period)[]> CpuCounters = new(FindCpuCounters);

    internal static int EffectiveProcessorCount()
    {
        var cpu = ReadCpuQuota();
        return EffectiveProcessorCount(Environment.ProcessorCount, cpu.Quota, cpu.Period);
    }

    internal static int MaximumConcurrentStarts(int ceiling)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(ceiling, 1);
        return Math.Clamp(EffectiveProcessorCount(), 1, ceiling);
    }

    internal static int EffectiveProcessorCount(int visible, long quota, long period)
    {
        if (visible < 1)
            visible = 1;

        if (quota <= 0 || period <= 0)
            return visible;

        var quotaCount = (int)Math.Ceiling((double)quota / period);
        return Math.Max(1, Math.Min(visible, quotaCount));
    }

    internal static (long Quota, long Period) ReadCpuQuota()
    {
        (long Quota, long Period) tightest = default;

        foreach (var (quotaPath, periodPath) in CpuCounters.Value)
        {
            try
            {
                long quota;
                long period;

                if (quotaPath == periodPath)
                {
                    var fields = File.ReadAllText(quotaPath).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);

                    if (fields.Length != 2 ||
                        fields[0].Equals("max", StringComparison.OrdinalIgnoreCase) ||
                        !long.TryParse(fields[0], CultureInfo.InvariantCulture, out quota) ||
                        quota <= 0 ||
                        !long.TryParse(fields[1], CultureInfo.InvariantCulture, out period) ||
                        period <= 0)
                    {
                        continue;
                    }
                }
                else
                {
                    if (!long.TryParse(File.ReadAllText(quotaPath).Trim(), CultureInfo.InvariantCulture, out quota) ||
                        quota <= 0 ||
                        !long.TryParse(File.ReadAllText(periodPath).Trim(), CultureInfo.InvariantCulture, out period) ||
                        period <= 0)
                    {
                        continue;
                    }
                }

                if (tightest.Period == 0 ||
                    (double)quota / period < (double)tightest.Quota / tightest.Period)
                {
                    tightest = (quota, period);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // The process host sample remains available when cgroup counters are unavailable.
            }
        }

        return tightest;
    }

    static (string Quota, string Period)[] FindCpuCounters()
    {
        if (!OperatingSystem.IsLinux())
            return [];

        var counters = new HashSet<(string Quota, string Period)>();

        try
        {
            foreach (var line in File.ReadLines("/proc/self/cgroup"))
            {
                var fields = line.Split(':', 3);

                if (fields.Length != 3)
                    continue;

                if (fields[1].Length == 0)
                {
                    AddCpuMaxCounters("/sys/fs/cgroup", fields[2], counters);
                }
                else if (fields[1].Split(',').Contains("cpu"))
                {
                    foreach (var root in new[] { "/sys/fs/cgroup/cpu,cpuacct", "/sys/fs/cgroup/cpuacct,cpu",
                                 "/sys/fs/cgroup/cpu" })
                    {
                        AddCpuV1Counters(root, fields[2], counters);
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

    static void AddCpuMaxCounters(
        string root,
        string group,
        HashSet<(string Quota, string Period)> counters
    )
    {
        var directory = Path.GetFullPath(Path.Combine(root, group.TrimStart('/')));

        while (directory.Length >= root.Length)
        {
            var candidate = Path.Combine(directory, "cpu.max");

            if (File.Exists(candidate))
                counters.Add((candidate, candidate));

            if (directory == root)
                break;

            var parent = Path.GetDirectoryName(directory);

            if (parent is null)
                break;

            directory = parent;
        }
    }

    static void AddCpuV1Counters(
        string root,
        string group,
        HashSet<(string Quota, string Period)> counters
    )
    {
        var directory = Path.GetFullPath(Path.Combine(root, group.TrimStart('/')));

        while (directory.Length >= root.Length)
        {
            var quota = Path.Combine(directory, "cpu.cfs_quota_us");
            var period = Path.Combine(directory, "cpu.cfs_period_us");

            if (File.Exists(quota) && File.Exists(period))
                counters.Add((quota, period));

            if (directory == root)
                break;

            var parent = Path.GetDirectoryName(directory);

            if (parent is null)
                break;

            directory = parent;
        }
    }
}
