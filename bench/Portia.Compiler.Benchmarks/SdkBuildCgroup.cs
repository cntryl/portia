using System.Diagnostics;
using System.Globalization;
using System.Text.Json;

namespace Cntryl.Portia.Compiler.Benchmarks;

sealed record SdkBuildCommand(double Milliseconds, string Log);
sealed record SdkBuildObservation(SdkBuildCommand? Command, HostRun Host, string? Error);

static class SdkBuildCgroup
{
    public const string WorkerOption = "sdk-build-worker";
    const string Ready = "ready";
    const string Build = "build";

    public static void ValidateParent(string parent)
    {
        if (!File.Exists(Path.Combine(parent, "cgroup.controllers")))
            throw new ArgumentException("Specify a delegated cgroup v2 parent with --cgroup.", nameof(parent));

        for (var directory = new DirectoryInfo(parent); directory is not null; directory = directory.Parent)
        {
            if (directory.LinkTarget is not null)
                throw new ArgumentException("Specify the direct cgroup path, including its ancestors.", nameof(parent));

            var quota = Path.Combine(directory.FullName, "cpu.max");

            if (File.Exists(quota) && !File.ReadAllText(quota).StartsWith("max ", StringComparison.Ordinal))
                throw new InvalidOperationException("The SDK build cgroup has a CPU quota at " + quota + ".");
        }
    }

    public static async Task<SdkBuildObservation> RunAsync(
        string parent,
        string workingDirectory,
        string[] arguments,
        CancellationToken ct
    )
    {
        var group = Path.Combine(parent, "portia-sdk-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(group);

        try
        {
            return await RunInGroupAsync(group, workingDirectory, arguments, ct).ConfigureAwait(false);
        }
        finally
        {
            if (Populated(group))
            {
                Kill(group);
                var grace = Stopwatch.StartNew();

                while (Populated(group) && grace.Elapsed < TimeSpan.FromSeconds(2))
                    await Task.Delay(50, CancellationToken.None).ConfigureAwait(false);
            }

            Directory.Delete(group);
        }
    }

    static async Task<SdkBuildObservation> RunInGroupAsync(
        string group,
        string workingDirectory,
        string[] arguments,
        CancellationToken ct
    )
    {
        _ = ParseCpuStatistics(File.ReadLines(Path.Combine(group, "cpu.stat")));

        if (!File.Exists(Path.Combine(group, "cgroup.kill")))
            throw new InvalidOperationException("The SDK build cgroup requires cgroup.kill to stop compiler descendants.");

        Kill(group);
        var info = new ProcessStartInfo("dotnet")
        {
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };

        foreach (var argument in new[] { typeof(SdkBuildCgroup).Assembly.Location, WorkerOption, group }.Concat(arguments))
            info.ArgumentList.Add(argument);

        using var worker = Process.Start(info) ?? throw new InvalidOperationException("Could not start the SDK build worker.");
        var stderr = worker.StandardError.ReadToEndAsync(CancellationToken.None);

        try
        {
            var ready = await worker.StandardOutput.ReadLineAsync(ct).ConfigureAwait(false);

            if (ready != Ready)
            {
                var detail = ready ?? await stderr.WaitAsync(ct).ConfigureAwait(false);
                throw new InvalidOperationException("The SDK build worker did not join its cgroup. " + detail);
            }

            using var monitor = new HostMonitor(workload: () => ParseCpuStatistics(File.ReadLines(Path.Combine(group, "cpu.stat"))));
            await worker.StandardInput.WriteLineAsync(Build.AsMemory(), ct).ConfigureAwait(false);
            worker.StandardInput.Close();
            var stdout = worker.StandardOutput.ReadToEndAsync(CancellationToken.None);
            var exited = worker.WaitForExitAsync(ct);

            while (!exited.IsCompleted)
            {
                _ = await Task.WhenAny(exited, Task.Delay(1000, ct)).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();

                if (!exited.IsCompleted && !monitor.Observe())
                {
                    Kill(group);
                    break;
                }
            }

            await exited.ConfigureAwait(false);
            var host = monitor.Complete();

            if (Populated(group))
                return new SdkBuildObservation(null, host, "SDK build worker left running processes in its cgroup.");

            var output = await stdout.WaitAsync(ct).ConfigureAwait(false);
            var errors = await stderr.WaitAsync(ct).ConfigureAwait(false);

            if (worker.ExitCode != 0)
            {
                var error = host.Accepted ? $"SDK build worker exited {worker.ExitCode}:\n{errors}{output}" : HostRejection(host);
                return new SdkBuildObservation(null, host, error);
            }

            var command = JsonSerializer.Deserialize<SdkBuildCommand>(output, Campaign.Json);

            return command is null || !double.IsFinite(command.Milliseconds) || command.Milliseconds <= 0
                ? new SdkBuildObservation(null, host, "SDK build worker did not report a valid clean build.")
                : new SdkBuildObservation(command, host, host.Accepted ? null : HostRejection(host));
        }
        finally
        {
            try
            {
                if (!worker.HasExited)
                {
                    try
                    { Kill(group); }
                    finally
                    {
                        if (!worker.HasExited)
                        {
                            try
                            { worker.Kill(entireProcessTree: true); }
                            catch (InvalidOperationException) when (worker.HasExited)
                            { }
                        }
                    }
                }
            }
            finally
            { await worker.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false); }
        }
    }

    public static async Task RunWorkerAsync(string group, string[] arguments, CancellationToken ct)
    {
        File.WriteAllText(Path.Combine(group, "cgroup.procs"), Environment.ProcessId.ToString(CultureInfo.InvariantCulture));
        Console.WriteLine(Ready);

        if (await Console.In.ReadLineAsync(ct).ConfigureAwait(false) != Build)
            throw new InvalidOperationException("The SDK build controller did not acknowledge readiness.");

        var timer = Stopwatch.StartNew();
        var log = await CompilerProcess.RunAsync("dotnet", arguments, Environment.CurrentDirectory, ct).ConfigureAwait(false);
        Console.WriteLine(JsonSerializer.Serialize(new SdkBuildCommand(timer.Elapsed.TotalMilliseconds, log), Campaign.Json));
    }

    static bool Populated(string group) => File.ReadLines(Path.Combine(group, "cgroup.events"))
        .Contains("populated 1", StringComparer.Ordinal);

    static void Kill(string group) => File.WriteAllText(Path.Combine(group, "cgroup.kill"), "1");

    static string HostRejection(HostRun host) => "host rejected: " + string.Join("; ", host.Reasons);

    internal static (double CpuMilliseconds, long ThrottledMicroseconds) ParseCpuStatistics(IEnumerable<string> rows)
    {
        long? usage = null;
        long? throttled = null;

        foreach (var row in rows)
        {
            if (row.StartsWith("usage_usec ", StringComparison.Ordinal))
                usage = Read(row, usage);
            else if (row.StartsWith("throttled_usec ", StringComparison.Ordinal))
                throttled = Read(row, throttled);
        }

        if (usage is null || throttled is null)
            throw new InvalidOperationException("Cgroup cpu.stat must include usage_usec and throttled_usec. Enable the CPU controller.");

        return (usage.Value / 1000d, throttled.Value);

        static long Read(string row, long? prior) =>
            prior is null && long.TryParse(row.AsSpan(row.IndexOf(' ', StringComparison.Ordinal) + 1), NumberStyles.None,
                CultureInfo.InvariantCulture, out var value)
                ? value
                : throw new InvalidOperationException("Invalid or duplicate cgroup cpu.stat counter: " + row);
    }
}
