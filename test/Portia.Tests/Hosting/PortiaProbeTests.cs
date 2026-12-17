using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;

namespace Cntryl.Portia;

/// <summary>Exercises the same lifecycle and readiness checks in generic and HTTP hosts.</summary>
public sealed class PortiaProbeTests
{
    /// <summary>Only a started host that accepts work evaluates readiness dependencies.</summary>
    [Fact]
    public async Task ShouldKeepLivenessIndependentGivenStartupAndDrain()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var builder = Host.CreateApplicationBuilder();
        var dependency = new Dependency();
        _ = builder.Services.AddSingleton(dependency);
        _ = builder.Services.AddPortiaProbes().AddReadinessCheck<DependencyCheck>("required-state");
        using var host = builder.Build();
        var probes = host.Services.GetRequiredService<PortiaProbes>();

        // Act
        var startupBefore = await probes.CheckAsync(PortiaProbeKind.Startup, ct);
        var readinessBefore = await probes.CheckAsync(PortiaProbeKind.Readiness, ct);
        await host.StartAsync(ct);
        var startupAfter = await probes.CheckAsync(PortiaProbeKind.Startup, ct);
        var readinessAfter = await probes.CheckAsync(PortiaProbeKind.Readiness, ct);
        host.Services.GetRequiredService<IHostApplicationLifetime>().StopApplication();
        var livenessDuringDrain = await probes.CheckAsync(PortiaProbeKind.Liveness, ct);
        var readinessDuringDrain = await probes.CheckAsync(PortiaProbeKind.Readiness, ct);
        var startupDuringDrain = await probes.CheckAsync(PortiaProbeKind.Startup, ct);
        await host.StopAsync(ct);

        // Assert
        Assert.Equal(HealthStatus.Unhealthy, startupBefore.Status);
        Assert.Equal(HealthStatus.Unhealthy, readinessBefore.Status);
        Assert.Equal(HealthStatus.Healthy, startupAfter.Status);
        Assert.Equal(HealthStatus.Healthy, readinessAfter.Status);
        Assert.Equal(HealthStatus.Healthy, livenessDuringDrain.Status);
        Assert.Equal(HealthStatus.Unhealthy, readinessDuringDrain.Status);
        Assert.Equal(HealthStatus.Healthy, startupDuringDrain.Status);
        Assert.Equal(1, dependency.Calls);
    }

    /// <summary>HTTP probes expose a status code and recover when required state becomes ready.</summary>
    [Fact]
    public async Task ShouldExposeOnlyStatusGivenARequiredDependencyIsDegradedThenRecovers()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseTestServer();
        var dependency = new Dependency { Status = HealthStatus.Degraded };
        _ = builder.Services.AddSingleton(dependency);
        _ = builder.Services.AddPortiaProbes().AddReadinessCheck<DependencyCheck>("required-state");
        _ = builder.Services.AddHealthChecks().AddCheck("diagnostics", () => HealthCheckResult.Unhealthy());
        await using var app = builder.Build();
        _ = app.MapGroup("/management").MapPortiaProbes();
        await app.StartAsync(ct);
        using var client = app.GetTestClient();

        // Act
        using var startup = await client.GetAsync("/management/startupz", ct);
        using var live = await client.GetAsync("/management/livez", ct);
        using var pending = await client.GetAsync("/management/readyz", ct);
        var body = await pending.Content.ReadAsStringAsync(ct);
        dependency.Status = HealthStatus.Healthy;
        using var ready = await client.GetAsync("/management/readyz", ct);
        app.Lifetime.StopApplication();
        using var draining = await client.GetAsync("/management/readyz", ct);

        // Assert
        Assert.Equal(HttpStatusCode.OK, startup.StatusCode);
        Assert.Equal(HttpStatusCode.OK, live.StatusCode);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, pending.StatusCode);
        Assert.Empty(body);
        Assert.True(pending.Headers.CacheControl?.NoStore);
        Assert.Equal(HttpStatusCode.OK, ready.StatusCode);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, draining.StatusCode);
        Assert.Equal(2, dependency.Calls);
    }

    /// <summary>Readiness remains unhealthy while an assigned bootstrap is pending and recovers on completion.</summary>
    [Fact]
    public async Task ShouldGateReadinessGivenAnIncompleteBootstrap()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var runtime = new ProcessorRuntimeStatusRegistry();
        var schedules = new ScheduleRuntimeStatusRegistry();
        var builder = Host.CreateApplicationBuilder();
        _ = builder.Services.AddSingleton(runtime);
        _ = builder.Services.AddSingleton(schedules);
        _ = builder.Services.AddSingleton(new WorkerAdmission(8, TimeProvider.System));
        schedules.Record("schedule://test/work/item/run", RequestDeliveryOutcome.Skipped, DateTimeOffset.UtcNow);
        _ = builder.Services.AddPortia().AddBootstrap<ReadinessBootstrapHandler>("reference-data");
        _ = builder.Services.AddPortiaProbes();
        using var host = builder.Build();
        using var ownership = new CancellationTokenSource();
        var observation = runtime.Start(new WorkloadIdentity("reference-data"), 1, TimeProvider.System,
            ownership.Token, bootstrap: true);
        observation.Set("pending", "prerequisite", "dependency_unavailable", "check_prerequisites");
        var journal = runtime.Start(new WorkloadIdentity("projector"), 3, TimeProvider.System, ownership.Token);
        var now = DateTimeOffset.UtcNow;
        journal.SetJournalWait(new OperationalJournalWait("ownership-acquisition", "workload-lock-conflict",
            now.AddSeconds(-35), now.AddSeconds(5), 3), TimeSpan.FromSeconds(30), now);
        await host.StartAsync(ct);
        var probes = host.Services.GetRequiredService<PortiaProbes>();

        // Act
        var pending = await probes.CheckAsync(PortiaProbeKind.Readiness, ct);
        observation.Set("completed", "bootstrap", next: "none");
        var completed = await probes.CheckAsync(PortiaProbeKind.Readiness, ct);
        await host.StopAsync(ct);

        // Assert
        Assert.Equal(HealthStatus.Unhealthy, pending.Status);
        Assert.Equal(1, pending.Entries["portia_worker_runtime"].Data["bootstrap_incomplete"]);
        Assert.Equal(8, pending.Entries["portia_worker_runtime"].Data["worker_admission_target"]);
        Assert.Equal(1, pending.Entries["portia_worker_runtime"].Data["handoff_overdue"]);
        Assert.Equal(1L, pending.Entries["portia_worker_runtime"].Data["schedule_skipped"]);
        Assert.Equal(HealthStatus.Healthy, completed.Status);
    }

    /// <summary>Mapping without the shared registration fails during composition.</summary>
    [Fact]
    public async Task ShouldRejectProbeMappingGivenOnlyStandardHealthChecksAreRegistered()
    {
        // Arrange
        var builder = WebApplication.CreateSlimBuilder();
        _ = builder.Services.AddHealthChecks();
        await using var app = builder.Build();

        // Act
        var error = Record.Exception(() => app.MapPortiaProbes());

        // Assert
        Assert.Contains("AddPortiaProbes", Assert.IsType<InvalidOperationException>(error).Message, StringComparison.Ordinal);
    }

    sealed class Dependency
    {
        internal volatile HealthStatus Status = HealthStatus.Healthy;
        internal int Calls;
    }

    sealed class DependencyCheck(Dependency dependency) : IHealthCheck
    {
        public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
        {
            _ = Interlocked.Increment(ref dependency.Calls);
            return Task.FromResult(new HealthCheckResult(dependency.Status, "internal dependency details"));
        }
    }

    sealed class ReadinessBootstrapHandler : IBootstrapHandler
    {
        public ValueTask<Result> HandleAsync(CancellationToken ct) => ValueTask.FromResult(Result.Success);
    }
}
