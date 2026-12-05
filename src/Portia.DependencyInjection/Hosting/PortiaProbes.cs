using System.Collections.ObjectModel;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;

namespace Cntryl.Portia;

/// <summary>The lifecycle checks that a Portia host can expose.</summary>
public enum PortiaProbeKind
{
    /// <summary>Local host startup has completed.</summary>
    Startup,

    /// <summary>The host is responsive.</summary>
    Liveness,

    /// <summary>The host is accepting work and its required checks are healthy.</summary>
    Readiness
}

/// <summary>Evaluates the same startup, liveness, and readiness probes in any host.</summary>
public sealed class PortiaProbes
{
    internal const string ReadinessTag = "portia.ready";

    static readonly HealthReport Healthy = new(ReadOnlyDictionary<string, HealthReportEntry>.Empty, TimeSpan.Zero);
    static readonly HealthReport Starting = Unhealthy("The host is starting.");
    static readonly HealthReport Draining = Unhealthy("The host is draining.");

    readonly IHostApplicationLifetime _lifetime;
    readonly HealthCheckService _checks;
    readonly PortiaDependencyStartup? _startup;

    internal PortiaProbes(IHostApplicationLifetime lifetime, HealthCheckService checks, PortiaDependencyStartup? startup)
    {
        _lifetime = lifetime;
        _checks = checks;
        _startup = startup;
    }

    /// <summary>Evaluates a probe and returns its health report.</summary>
    /// <param name="kind">The lifecycle condition to evaluate.</param>
    /// <param name="ct">Cancels the evaluation.</param>
    /// <returns>The report for this probe.</returns>
    public Task<HealthReport> CheckAsync(PortiaProbeKind kind, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        return kind switch
        {
            PortiaProbeKind.Startup => Task.FromResult(_lifetime.ApplicationStarted.IsCancellationRequested
                ? Healthy : Starting),
            PortiaProbeKind.Liveness => Task.FromResult(Healthy),
            PortiaProbeKind.Readiness => CheckReadinessAsync(ct),
            _ => throw new ArgumentOutOfRangeException(nameof(kind))
        };
    }

    async Task<HealthReport> CheckReadinessAsync(CancellationToken ct)
    {
        if (_lifetime.ApplicationStopping.IsCancellationRequested)
            return Draining;

        if (!_lifetime.ApplicationStarted.IsCancellationRequested)
            return _startup?.StartupReport() ?? Starting;

        var ordinary = _checks.CheckHealthAsync(static registration => registration.Tags.Contains(ReadinessTag), ct);

        if (_startup is null)
        {
            var report = await ordinary.ConfigureAwait(false);
            return _lifetime.ApplicationStopping.IsCancellationRequested ? Draining : report;
        }


        var dependencies = _startup.CheckReadinessAsync(ct);
        await Task.WhenAll(ordinary, dependencies).ConfigureAwait(false);

        if (_lifetime.ApplicationStopping.IsCancellationRequested)
            return Draining;


        var entries = new Dictionary<string, HealthReportEntry>(ordinary.Result.Entries, StringComparer.Ordinal);

        foreach (var entry in dependencies.Result.Entries)
        {
            var name = entry.Key;

            while (!entries.TryAdd(name, entry.Value))
                name = "dependency:" + name;
        }

        var elapsed = ordinary.Result.TotalDuration > dependencies.Result.TotalDuration
            ? ordinary.Result.TotalDuration : dependencies.Result.TotalDuration;
        return new HealthReport(entries, elapsed);
    }

    static HealthReport Unhealthy(string description) => new(
        new ReadOnlyDictionary<string, HealthReportEntry>(new Dictionary<string, HealthReportEntry>
        {
            ["host"] = new(HealthStatus.Unhealthy, description, TimeSpan.Zero, null, null)
        }),
        TimeSpan.Zero);
}
