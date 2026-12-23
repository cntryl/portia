using System.Security.Claims;
using System.Text.Json;
using Microsoft.Extensions.Configuration;

namespace Cntryl.Portia;

/// <summary>Verifies checkpoint-derived processor inspection, scoped authorization, and partial observations.</summary>
public sealed class ProcessorStatusTests
{
    const string AdministratorRole = "platform-operators";

    /// <summary>Wildcard schedules cannot retain an unbounded set of tenant routes in the worker.</summary>
    [Fact]
    public void ShouldKeepDeclaredStatusAndTotalsGivenManyDynamicScheduleRoutes()
    {
        // Arrange
        var schedules = new ScheduleRuntimeStatusRegistry();
        var at = DateTimeOffset.UnixEpoch;
        const string declared = "schedule://test/work/item/run";
        schedules.Register(declared, 1);
        schedules.Record(declared, RequestDeliveryOutcome.Completed, at);

        // Act
        for (var i = 0; i < 2048; i++)
            schedules.Record($"schedule://tenant{i}/work/item/run", RequestDeliveryOutcome.Skipped, at);

        // Assert
        var observations = schedules.ObserveAll();
        Assert.Equal(1025, observations.Length);
        Assert.Equal(1024, schedules.ObserveOverflow().SkippedFirings);
        Assert.Equal(2048, observations.Sum(item => item.SkippedFirings) + schedules.ObserveOverflow().SkippedFirings);
        Assert.Null(schedules.Observe("schedule://tenant2047/work/item/run"));
        Assert.Equal(1, schedules.Observe(declared)?.CompletedFirings);
        Assert.Equal(0, schedules.Observe(declared)?.SkippedFirings);
        Assert.Null(schedules.Observe("schedule://unseen/work/item/run"));
    }

    /// <summary>Checkpoint-derived status retains live worker pressure even while the processor is idle.</summary>
    [Fact]
    public async Task ShouldIncludeWorkerAdmissionGivenIdleProcessor()
    {
        // Arrange
        var services = Services(new StatusCheckpointStore());
        var runtime = new ProcessorRuntimeStatusRegistry();
        _ = services.AddSingleton(runtime);
        _ = services.AddPortia().AddReactor<GlobalStatusReactor>("processor", GlobalStatusReactor.Source);
        var live = runtime.Start(new WorkloadIdentity("processor"), 3, TimeProvider.System, CancellationToken.None);
        live.Set("idle");
        var admission = new WorkerAdmission(4, TimeProvider.System);
        live.SetAdmission(admission, Array.Empty<string>());
        var pressure = new WorkerHostPressureSample(1, 64, 512, true, false);
        admission.ObserveHostPressure(pressure);
        admission.ObserveHostPressure(pressure);
        await using var provider = services.BuildServiceProvider();

        // Act
        var result = await SendAsync(provider, new GetProcessorStatus("processor"));

        // Assert
        Assert.True(result.IsSuccess);
        Assert.Equal(2, result.Value.Execution?.WorkerAdmission?.Target);
        Assert.Equal(4, result.Value.Execution?.WorkerAdmission?.Maximum);
        Assert.Equal("host_memory", result.Value.Execution?.WorkerAdmission?.Reason);
    }

    /// <summary>Bootstrap status exposes its assigned execution state without inventing a checkpoint.</summary>
    [Fact]
    public async Task ShouldReportBootstrapStateGivenAssignedBootstrap()
    {
        // Arrange
        var store = new StatusCheckpointStore();
        var services = Services(store);
        var runtime = new ProcessorRuntimeStatusRegistry();
        _ = services.AddSingleton(runtime);
        var builder = services.AddPortia().RequireAuthorization();
        _ = builder.AddBootstrap<StatusBootstrapHandler>("bootstrap");
        using var owner = new CancellationTokenSource();
        var live = runtime.Start(new WorkloadIdentity("bootstrap"), 1, TimeProvider.System, owner.Token);
        live.Set("pending", "prerequisite", "dependency_unavailable", "check_prerequisites");
        var admission = new WorkerAdmission(6, TimeProvider.System);
        live.SetAdmission(admission, Array.Empty<string>());
        var pressure = new WorkerHostPressureSample(1, 64, 512, true, false);
        admission.ObserveHostPressure(pressure);
        admission.ObserveHostPressure(pressure);

        await using var provider = services.BuildServiceProvider();

        // Act
        var result = await SendAsync(provider, new GetProcessorStatus("bootstrap"));

        // Assert
        Assert.True(result.IsSuccess);
        Assert.Equal("bootstrap", result.Value.Kind);
        Assert.Null(result.Value.Progress);
        Assert.Equal("pending", result.Value.Execution?.Phase);
        Assert.Equal("dependency_unavailable", result.Value.Execution?.Reason);
        Assert.Equal(3, result.Value.Execution?.WorkerAdmission?.Target);
        Assert.Equal("host_memory", result.Value.Execution?.WorkerAdmission?.Reason);
        Assert.Empty(store.Reads);
    }

    /// <summary>Reports completed, skipped, and lost firings for a schedule route.</summary>
    [Fact]
    public async Task ShouldReportScheduleFiringsGivenObservedOutcomes()
    {
        // Arrange
        var services = Services(new StatusCheckpointStore());
        var route = "schedule://test/work/item/run";
        var schedules = new ScheduleRuntimeStatusRegistry();
        var completedAt = new DateTimeOffset(2026, 12, 16, 12, 0, 0, TimeSpan.Zero);
        schedules.Record(route, RequestDeliveryOutcome.Completed, completedAt);
        schedules.Record(route, RequestDeliveryOutcome.Skipped, completedAt.AddMinutes(1));
        schedules.Record(route, RequestDeliveryOutcome.Lost, completedAt.AddMinutes(2));
        _ = services.AddSingleton(schedules);
        var builder = services.AddPortia().RequireAuthorization();
        _ = builder.AddProcessorStatus();
        await using var provider = services.BuildServiceProvider();

        // Act
        var result = await SendAsync(provider, new GetProcessorStatus(route));

        // Assert
        Assert.True(result.IsSuccess);
        Assert.Equal("schedule", result.Value.Kind);
        Assert.Equal(route, result.Value.Pattern);
        Assert.Equal(1, result.Value.Schedule?.CompletedFirings);
        Assert.Equal(1, result.Value.Schedule?.SkippedFirings);
        Assert.Equal(1, result.Value.Schedule?.LostFirings);
        Assert.Equal(completedAt, result.Value.Schedule?.LastSuccessAt);
    }

    /// <summary>Reads committed progress without beginning a projection or executing a reaction.</summary>
    /// <param name="reactor">Whether to inspect a reactor instead of a projector.</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ShouldReadAuthoritativeProgressGivenProjectorOrReactorNotRunning(bool reactor)
    {
        // Arrange
        var checkpoint = new StatusCheckpointStore();
        var identity = new CheckpointIdentity("registered-name", EventStreamPattern.ForPattern("global", "events"));
        checkpoint.Set(identity, "opaque-committed");
        var progress = new StatusProgressReader();
        var services = Services(checkpoint);
        _ = services.AddSingleton<IDomainEventProgressReader>(progress);
        var builder = services.AddPortia().RequireAuthorization();

        if (reactor)
            _ = builder.AddReactor<GlobalStatusReactor>(identity.ComponentName, GlobalStatusReactor.Source);
        else
            _ = builder.AddProjector<GlobalStatusProjector, IProjectionStore>(new CheckpointIdentity(identity.ComponentName, GlobalStatusProjector.Source));

        await using var provider = services.BuildServiceProvider();

        // Act
        var result = await SendAsync(provider, new GetProcessorStatus(identity.ComponentName));

        // Assert
        Assert.True(result.IsSuccess);
        Assert.Equal(reactor ? "reactor" : "projector", result.Value.Kind);
        Assert.Equal(identity.ComponentName, result.Value.Processor);
        Assert.Equal(identity.Pattern.ToString(), result.Value.Pattern);
        Assert.Equal("opaque-committed", result.Value.Progress!.Position.Value);
        Assert.Equal("opaque-head", result.Value.Progress!.SourcePosition?.Value);
        Assert.Equal(3UL, result.Value.Progress!.PendingEvents);
        Assert.False(result.Value.Progress!.IsCaughtUp);
        Assert.Equal(identity, Assert.Single(checkpoint.Reads));
        Assert.Equal(identity.Pattern, progress.Pattern);
        Assert.Equal("opaque-committed", progress.Position.Value);
        Assert.Equal(0, checkpoint.Writes);
        Assert.Empty(provider.GetRequiredService<RequestRegistry>().UnprotectedRequestTypes);
    }

    /// <summary>Reads only the requested tenant and configured rebuild generation.</summary>
    [Fact]
    public async Task ShouldBindExactTenantAndRebuildGenerationGivenTenantScopedTarget()
    {
        // Arrange
        var store = new StatusCheckpointStore();
        var pattern = EventStreamPattern.ForPattern("tenant-a", "events");
        var identity = new CheckpointIdentity("tenant-projector", pattern, "candidate");
        store.Set(identity, "tenant-a-candidate");
        store.Set(new CheckpointIdentity(identity.ComponentName, pattern), "live");
        store.Set(new CheckpointIdentity(identity.ComponentName,
            EventStreamPattern.ForPattern("tenant-b", "events"), "candidate"), "tenant-b-candidate");
        var services = Services(store);
        _ = services.AddSingleton<ITenantDirectory>(new FixedTenantDirectory(new TenantId("tenant-a")));
        _ = services.AddPortia().AddProjector<TenantStatusProjector, IProjectionStore>(new CheckpointIdentity(identity.ComponentName, TenantStatusProjector.TenantSource, "candidate"));
        await using var provider = services.BuildServiceProvider();

        // Act
        var result = await SendAsync(provider, new GetProcessorStatus(identity.ComponentName, "tenant-a"), "tenant-a");

        // Assert
        Assert.True(result.IsSuccess);
        Assert.Equal("tenant-a", result.Value.Tenant);
        Assert.Equal("candidate", result.Value.RebuildId);
        Assert.Equal(pattern.ToString(), result.Value.Pattern);
        Assert.Equal("tenant-a-candidate", result.Value.Progress!.Position.Value);
        Assert.Null(result.Value.Progress!.PendingEvents);
        Assert.Null(result.Value.Progress!.IsCaughtUp);
        Assert.Equal(identity, Assert.Single(store.Reads));
        Assert.Equal(0, store.Writes);
    }

    /// <summary>Allows configured administrators without requiring an application-owned application policy.</summary>
    /// <param name="reactor">Whether to inspect a reactor instead of a projector.</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ShouldAllowAdministratorGivenConfiguredRoleWithoutAdditionalPolicy(bool reactor)
    {
        // Arrange
        var store = new StatusCheckpointStore();
        var identity = new CheckpointIdentity("component", EventStreamPattern.ForPattern("global", "events"));
        store.Set(identity, "native-progress");
        var services = new ServiceCollection();
        _ = services.AddScoped<IProjectionStore>(_ => store);
        _ = services.AddSingleton<IProjectionCheckpointStore>(store);
        _ = services.AddSingleton<IConfiguration>(Configuration());
        _ = services.AddSingleton<IDomainEventProgressReader>(new StatusProgressReader());
        var builder = services.AddPortia().RequireAuthorization();

        if (reactor)
            _ = builder.AddReactor<GlobalStatusReactor>(identity.ComponentName, GlobalStatusReactor.Source);
        else
            _ = builder.AddProjector<GlobalStatusProjector, IProjectionStore>(new CheckpointIdentity(identity.ComponentName, GlobalStatusProjector.Source));

        // Act
        await using var provider = services.BuildServiceProvider();

        // Assert

        var result = await SendAsync(provider, new GetProcessorStatus(identity.ComponentName));

        Assert.True(result.IsSuccess);
        Assert.Equal("native-progress", result.Value.Progress!.Position.Value);
        Assert.Equal(3UL, result.Value.Progress!.PendingEvents);
        Assert.Equal(identity, Assert.Single(store.Reads));
        Assert.Equal(0, store.Writes);
    }

    /// <summary>Accepts administrator roles on an authenticated secondary identity using the shared operator guard.</summary>
    /// <param name="roleClaimType">The role claim type selected by the host's authentication scheme.</param>
    [Theory]
    [InlineData(ClaimTypes.Role)]
    [InlineData("roles")]
    public async Task ShouldAcceptAdministratorGivenAuthenticatedSecondaryIdentity(string roleClaimType)
    {
        // Arrange
        var store = new StatusCheckpointStore();
        var services = Services(store);
        _ = services.AddPortia().AddProjector<GlobalStatusProjector, IProjectionStore>(new CheckpointIdentity("projection", GlobalStatusProjector.Source));
        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        var authenticated = new ClaimsIdentity(
        [
            new Claim(ClaimTypes.NameIdentifier, "operator"), new Claim("scope", "global"),
            new Claim(roleClaimType, AdministratorRole)
        ], "test", ClaimTypes.Name, roleClaimType);
        var actor = new ClaimsPrincipal([new ClaimsIdentity(), authenticated]);

        // Act
        var result = await scope.ServiceProvider.GetRequiredService<IRequestBus>()
            .SendAsync(new GetProcessorStatus("projection"), actor, ct: TestContext.Current.CancellationToken);

        // Assert
        Assert.True(result.IsSuccess);
        Assert.Single(store.Reads);
    }

    /// <summary>A separate unauthenticated identity cannot supply the administrator role for inspection.</summary>
    /// <param name="roleClaimType">The role claim type selected by the host's authentication scheme.</param>
    [Theory]
    [InlineData(ClaimTypes.Role)]
    [InlineData("roles")]
    public async Task ShouldDenyAccessGivenUnauthenticatedAdministratorRoleOnMixedPrincipal(string roleClaimType)
    {
        // Arrange
        var store = new StatusCheckpointStore();
        var progress = new StatusProgressReader();
        var services = Services(store);
        _ = services.AddSingleton<IDomainEventProgressReader>(progress);
        _ = services.AddPortia().AddProjector<GlobalStatusProjector, IProjectionStore>(new CheckpointIdentity("projection", GlobalStatusProjector.Source));
        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        var ordinary = new ClaimsIdentity(
            [new Claim(ClaimTypes.NameIdentifier, "application-user"), new Claim("scope", "global")],
            "test", ClaimTypes.Name, roleClaimType);
        var unauthenticatedAdministrator = new ClaimsIdentity([new Claim(roleClaimType, AdministratorRole)],
            null, ClaimTypes.Name, roleClaimType);

        // Act
        var actor = new ClaimsPrincipal([ordinary, unauthenticatedAdministrator]);

        var result = await scope.ServiceProvider.GetRequiredService<IRequestBus>()
            .SendAsync(new GetProcessorStatus("projection"), actor, ct: TestContext.Current.CancellationToken);

        // Assert
        Assert.False(result.IsSuccess);
        Assert.Equal(RequestErrorKind.Forbidden, result.Error.Kind);
        Assert.Empty(store.Reads);
        Assert.Null(progress.Pattern);
    }

    /// <summary>Refuses unauthenticated actors and honors an optional application policy's scope restriction.</summary>
    /// <param name="actorScope">The actor's scope, or null for an unauthenticated actor.</param>
    /// <param name="error">The expected refusal classification.</param>
    [Theory]
    [InlineData("different-scope", RequestErrorKind.Forbidden)]
    [InlineData(null, RequestErrorKind.Unauthorized)]
    public async Task ShouldDenyInspectionGivenUnauthenticatedOrOutOfScopeCaller(
        string? actorScope,
        RequestErrorKind error
    )
    {
        // Arrange
        var store = new StatusCheckpointStore();
        var services = new ServiceCollection();
        _ = services.AddSingleton(store);
        _ = services.AddSingleton<IConfiguration>(Configuration());
        _ = services.AddPortia().AddRequestAuthorizer<ProcessorScopeAuthorizer>(AuthorizationStage.ResourceAccess);
        _ = services.AddPortia().AddProjector<GlobalStatusProjector, IProjectionStore>(new CheckpointIdentity("projection", GlobalStatusProjector.Source));
        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        var actor = actorScope is null ? RequestActor.Anonymous : SystemAdminActor(actorScope);

        // Act
        var result = await scope.ServiceProvider.GetRequiredService<IRequestBus>()
            .SendAsync(new GetProcessorStatus("projection"), actor, ct: TestContext.Current.CancellationToken);

        // Assert
        Assert.False(result.IsSuccess);
        Assert.Equal(error, result.Error.Kind);
        Assert.Empty(store.Reads);
    }

    /// <summary>Requires the configured administrator role even when application policy permits the actor's exact scope.</summary>
    /// <param name="reactor">Whether the requested component is a reactor instead of a projector.</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ShouldDenyBeforeReadingProgressGivenOrdinaryUser(bool reactor)
    {
        // Arrange
        var store = new StatusCheckpointStore();
        var progress = new StatusProgressReader();
        var services = Services(store);
        _ = services.AddSingleton<IDomainEventProgressReader>(progress);
        var builder = services.AddPortia().RequireAuthorization();

        if (reactor)
            _ = builder.AddReactor<GlobalStatusReactor>("component", GlobalStatusReactor.Source);
        else
            _ = builder.AddProjector<GlobalStatusProjector, IProjectionStore>(new CheckpointIdentity("component", GlobalStatusProjector.Source));

        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();

        // Act
        var actor = ProcessorScopeAuthorizer.Actor();

        var result = await scope.ServiceProvider.GetRequiredService<IRequestBus>()
            .SendAsync(new GetProcessorStatus("component"), actor, ct: TestContext.Current.CancellationToken);

        // Assert
        Assert.False(result.IsSuccess);
        Assert.Equal(RequestErrorKind.Forbidden, result.Error.Kind);
        Assert.Empty(store.Reads);
        Assert.Null(progress.Pattern);
    }

    /// <summary>Rejects missing, blank, and unheld administrator roles before reading any processor state.</summary>
    /// <param name="configuredRole">The configured role, or null when the configuration has no role entry.</param>
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("other-platform-operators")]
    public async Task ShouldDenyAccessGivenMissingBlankOrUnheldAdministratorRole(string? configuredRole)
    {
        // Arrange
        var store = new StatusCheckpointStore();
        var progress = new StatusProgressReader();
        var services = Services(store);
        _ = services.AddSingleton<IConfiguration>(Configuration(configuredRole));
        _ = services.AddSingleton<IDomainEventProgressReader>(progress);
        _ = services.AddPortia().AddProjector<GlobalStatusProjector, IProjectionStore>(new CheckpointIdentity("projection", GlobalStatusProjector.Source));
        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        // A missing configuration entry may use a host environment fallback. Keep the test actor
        // outside that fallback without mutating process-wide environment in parallel tests.
        var actorRole = configuredRole is null
            ? "unassigned-" + Environment.GetEnvironmentVariable("PORTIA_SYSTEM_ADMIN_ROLE")
            : AdministratorRole;

        // Act
        var actor = SystemAdminActor(role: actorRole);

        var result = await scope.ServiceProvider.GetRequiredService<IRequestBus>()
            .SendAsync(new GetProcessorStatus("projection"), actor, ct: TestContext.Current.CancellationToken);

        // Assert
        Assert.False(result.IsSuccess);
        Assert.Equal(RequestErrorKind.Forbidden, result.Error.Kind);
        Assert.Empty(store.Reads);
        Assert.Null(progress.Pattern);
    }

    /// <summary>Rejects unregistered, incorrectly scoped, and invalid targets before reading a checkpoint.</summary>
    /// <param name="processor">The requested component.</param>
    /// <param name="tenant">The requested tenant, or null for a global inspection.</param>
    /// <param name="error">The expected refusal classification.</param>
    [Theory]
    [InlineData("missing", null, RequestErrorKind.NotFound)]
    [InlineData("global-projector", "tenant-a", RequestErrorKind.Validation)]
    [InlineData("tenant-projector", null, RequestErrorKind.Validation)]
    [InlineData("tenant-projector", "invalid/tenant", RequestErrorKind.Validation)]
    public async Task ShouldRejectBeforeResolvingCheckpointGivenInvalidTarget(
        string processor,
        string? tenant,
        RequestErrorKind error
    )
    {
        // Arrange
        var store = new StatusCheckpointStore();
        var services = Services(store);
        _ = services.AddSingleton<ITenantDirectory>(new FixedTenantDirectory(new TenantId("tenant-a")));
        _ = services.AddPortia()
            .AddProjector<GlobalStatusProjector, IProjectionStore>(new CheckpointIdentity("global-projector", GlobalStatusProjector.Source))
            .AddProjector<TenantStatusProjector, IProjectionStore>(new CheckpointIdentity("tenant-projector", TenantStatusProjector.TenantSource));
        await using var provider = services.BuildServiceProvider();

        // Act
        var result = await SendAsync(provider, new GetProcessorStatus(processor, tenant), tenant ?? "global");

        // Assert
        Assert.False(result.IsSuccess);
        Assert.Equal(error, result.Error.Kind);
        Assert.Empty(store.Reads);
    }

    /// <summary>Inspects a tenant checkpoint without replaying, updating, or depending on the tenant directory.</summary>
    [Fact]
    public async Task ShouldReadTenantStatusGivenTenantDirectoryNotConsulted()
    {
        // Arrange
        var store = new StatusCheckpointStore();
        var pattern = EventStreamPattern.ForPattern("tenant-a", "events");
        var identity = new CheckpointIdentity("tenant-projection", pattern);
        store.Set(identity, "native-tenant-progress");
        var directory = new UnavailableStatusTenantDirectory();
        var services = Services(store);
        _ = services.AddSingleton<ITenantDirectory>(directory);
        _ = services.AddSingleton<IDomainEventProgressReader>(new StatusProgressReader());
        _ = services.AddPortia().AddProjector<TenantStatusProjector, IProjectionStore>(new CheckpointIdentity(identity.ComponentName, TenantStatusProjector.TenantSource));
        await using var provider = services.BuildServiceProvider();

        // Act
        var result = await SendAsync(provider, new GetProcessorStatus(identity.ComponentName, "tenant-a"), "tenant-a");

        // Assert
        Assert.True(result.IsSuccess);
        Assert.Equal("native-tenant-progress", result.Value.Progress!.Position.Value);
        Assert.Equal(pattern.ToString(), result.Value.Pattern);
        Assert.Equal(identity, Assert.Single(store.Reads));
        Assert.Equal(0, directory.Reads);
        Assert.Equal(0, store.Writes);
    }

    /// <summary>Retains the native checkpoint when an adapter returns an unrelated progress position.</summary>
    [Fact]
    public async Task ShouldRejectObservationGivenSourceObservationReplacingAuthoritativeCheckpoint()
    {
        // Arrange
        var store = new StatusCheckpointStore();
        store.Set(new CheckpointIdentity("projection", EventStreamPattern.ForPattern("global", "events")),
            "native-progress");
        var services = Services(store);
        _ = services.AddSingleton<IDomainEventProgressReader>(new MismatchedStatusProgressReader());
        _ = services.AddPortia().AddProjector<GlobalStatusProjector, IProjectionStore>(new CheckpointIdentity("projection", GlobalStatusProjector.Source));
        await using var provider = services.BuildServiceProvider();

        // Act
        var result = await SendAsync(provider, new GetProcessorStatus("projection"));

        // Assert
        Assert.True(result.IsSuccess);
        Assert.Equal("native-progress", result.Value.Progress!.Position.Value);
        Assert.Equal(nameof(InvalidOperationException), result.Value.SourceError);
        Assert.Null(result.Value.Progress!.SourcePosition);
        Assert.Null(result.Value.Progress!.PendingEvents);
        Assert.Null(result.Value.Progress!.IsCaughtUp);
        Assert.Equal(0, store.Writes);
    }

    /// <summary>An unavailable provider lease is explicit.</summary>
    /// <param name="reactor">Whether to inspect a reactor instead of a projector.</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ShouldReportOwnerUnavailableGivenConfirmedProviderObservation(bool reactor)
    {
        // Arrange
        var store = new StatusCheckpointStore();
        var pattern = EventStreamPattern.ForPattern("global", "events");
        var identity = new CheckpointIdentity("processor", pattern);
        store.Set(identity, "native-progress");
        var services = Services(store);
        _ = services.AddSingleton<IProcessorOwnerProbe>(new StatusOwnerProbe(available: false));

        _ = reactor
            ? services.AddPortia().AddReactor<GlobalStatusReactor>(identity.ComponentName, GlobalStatusReactor.Source)
            : services.AddPortia().AddProjector<GlobalStatusProjector, IProjectionStore>(new CheckpointIdentity(identity.ComponentName, GlobalStatusProjector.Source));
        await using var provider = services.BuildServiceProvider();

        // Act
        var result = await SendAsync(provider, new GetProcessorStatus(identity.ComponentName));

        // Assert
        Assert.True(result.IsSuccess);
        Assert.False(result.Value.Owner?.HasOwner);
        Assert.Equal("provider", result.Value.Owner?.Evidence);
        Assert.Null(result.Value.Owner?.Error);
        Assert.Equal("owner_unavailable", result.Value.Execution?.Phase);
        Assert.Equal("restore_worker", result.Value.Execution?.NextAction);
        Assert.Equal("native-progress", result.Value.Progress?.Position.Value);
    }

    /// <summary>An unknown owner probe remains explicit and actionable rather than appearing absent.</summary>
    /// <param name="reactor">Whether to inspect a reactor instead of a projector.</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ShouldReportOwnerUnknownGivenUnavailableProviderObservation(bool reactor)
    {
        // Arrange
        var store = new StatusCheckpointStore();
        var pattern = EventStreamPattern.ForPattern("global", "events");
        var identity = new CheckpointIdentity("processor", pattern);
        store.Set(identity, "native-progress");
        var services = Services(store);
        _ = services.AddSingleton<IProcessorOwnerProbe>(new StatusOwnerProbe(available: null));

        _ = reactor
            ? services.AddPortia().AddReactor<GlobalStatusReactor>(identity.ComponentName, GlobalStatusReactor.Source)
            : services.AddPortia().AddProjector<GlobalStatusProjector, IProjectionStore>(new CheckpointIdentity(identity.ComponentName, GlobalStatusProjector.Source));
        await using var provider = services.BuildServiceProvider();

        // Act
        var result = await SendAsync(provider, new GetProcessorStatus(identity.ComponentName));

        // Assert
        Assert.True(result.IsSuccess);
        Assert.Null(result.Value.Owner?.HasOwner);
        Assert.Equal("provider", result.Value.Owner?.Evidence);
        Assert.Equal(nameof(IOException), result.Value.Owner?.Error);
        Assert.Equal("observation_unavailable", result.Value.Execution?.Phase);
        Assert.Equal("owner", result.Value.Execution?.Stage);
        Assert.Equal(nameof(IOException), result.Value.Execution?.Reason);
        Assert.Equal("restore_dependency", result.Value.Execution?.NextAction);
    }

    /// <summary>Preserves caller cancellation instead of converting it to an unknown source observation.</summary>
    /// <param name="reactor">Whether to inspect a reactor instead of a projector.</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ShouldPropagateCancellationGivenCallerCancelledDuringSourceObservation(bool reactor)
    {
        // Arrange
        var store = new StatusCheckpointStore();
        var services = Services(store);
        using var cancellation = new CancellationTokenSource();
        _ = services.AddSingleton<IDomainEventProgressReader>(new FailingStatusProgressReader(cancellation));
        _ = reactor
            ? services.AddPortia().AddReactor<GlobalStatusReactor>("projection", GlobalStatusReactor.Source)
            : services.AddPortia().AddProjector<GlobalStatusProjector, IProjectionStore>(new CheckpointIdentity("projection", GlobalStatusProjector.Source));
        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();

        // Act
        var bus = scope.ServiceProvider.GetRequiredService<IRequestBus>();

        var exception = await Record.ExceptionAsync(async () =>
            await bus.SendAsync(new GetProcessorStatus("projection"), SystemAdminActor(), cancellation.Token));

        // Assert
        Assert.Equal(cancellation.Token, Assert.IsAssignableFrom<OperationCanceledException>(exception).CancellationToken);
        Assert.Single(store.Reads);
        Assert.Equal(0, store.Writes);
    }

    /// <summary>Preserves progress if source lag cannot be read.</summary>
    /// <param name="sourceUnavailable">Whether the source probe also fails.</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ShouldPreserveCheckpointAndSourceObservationGivenSourceAvailability(bool sourceUnavailable)
    {
        // Arrange
        var store = new StatusCheckpointStore();
        store.Set(new CheckpointIdentity("projection", EventStreamPattern.ForPattern("global", "events")),
            "native-progress");
        var services = Services(store);
        _ = services.AddSingleton<IDomainEventProgressReader>(sourceUnavailable
            ? new FailingStatusProgressReader()
            : new StatusProgressReader());
        _ = services.AddPortia().AddProjector<GlobalStatusProjector, IProjectionStore>(new CheckpointIdentity("projection", GlobalStatusProjector.Source));
        await using var provider = services.BuildServiceProvider();

        // Act
        var result = await SendAsync(provider, new GetProcessorStatus("projection"));

        // Assert
        Assert.True(result.IsSuccess);
        Assert.Equal("native-progress", result.Value.Progress!.Position.Value);
        Assert.Equal(sourceUnavailable ? nameof(IOException) : null, result.Value.SourceError);
        Assert.Equal(sourceUnavailable ? null : 3UL, result.Value.Progress!.PendingEvents);
        Assert.Single(store.Reads);
        Assert.Equal(0, store.Writes);
    }

    /// <summary>An authorized query identifies authoritative progress as unknown without failing.</summary>
    /// <param name="reactor">Whether to inspect a reactor instead of a projector.</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ShouldReturnAuthoritativeUnknownStatusGivenUnavailableCheckpoint(bool reactor)
    {
        // Arrange
        var store = new StatusCheckpointStore { CheckpointError = new IOException("private checkpoint detail") };
        var services = Services(store);

        _ = reactor
            ? services.AddPortia().AddReactor<GlobalStatusReactor>("projection", GlobalStatusReactor.Source)
            : services.AddPortia().AddProjector<GlobalStatusProjector, IProjectionStore>(new CheckpointIdentity("projection", GlobalStatusProjector.Source));
        await using var provider = services.BuildServiceProvider();
        Result<ProcessorStatus> status = default;

        // Act
        var error = await Record.ExceptionAsync(async () =>
            status = await SendAsync(provider, new GetProcessorStatus("projection")));

        // Assert
        Assert.Null(error);
        Assert.True(status.IsSuccess);
        Assert.Null(status.Value.Progress);
        Assert.Equal(nameof(IOException), status.Value.CheckpointError);
        Assert.NotNull(status.Value.CheckpointObservedAt);
        Assert.Equal("observation_unavailable", status.Value.Execution?.Phase);
        Assert.Equal("checkpoint", status.Value.Execution?.Stage);
        Assert.Equal(nameof(IOException), status.Value.Execution?.Reason);
        Assert.Equal("restore_dependency", status.Value.Execution?.NextAction);
        Assert.Null(status.Value.Owner?.HasOwner);
        Assert.Equal(0, store.Writes);
    }

    /// <summary>Reports live retry timing and the failure reason.</summary>
    /// <param name="reactor">Whether to inspect a reactor instead of a projector.</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ShouldReportLiveRetryEvidenceGivenWorkerWaiting(bool reactor)
    {
        // Arrange
        var store = new StatusCheckpointStore();
        var clock = new ManualTestClock();
        var services = Services(store);
        _ = services.AddSingleton<TimeProvider>(clock);
        _ = reactor
            ? services.AddPortia().AddReactor<GlobalStatusReactor>("projection", GlobalStatusReactor.Source)
            : services.AddPortia().AddProjector<GlobalStatusProjector, IProjectionStore>(new CheckpointIdentity("projection", GlobalStatusProjector.Source));
        await using var provider = services.BuildServiceProvider();
        var runtime = provider.GetRequiredService<ProcessorRuntimeStatusRegistry>();
        var worker = runtime.Start(new WorkloadIdentity("projection"), 6, clock, TestContext.Current.CancellationToken);
        var now = clock.GetUtcNow();
        var next = now.AddSeconds(5);
        worker.Set("retry_wait", "Handling", "Timeout", "retry_processing", next, 2);

        // Act
        var result = await SendAsync(provider, new GetProcessorStatus("projection"));

        // Assert
        Assert.True(result.IsSuccess);
        Assert.True(result.Value.Owner?.HasOwner);
        var execution = Assert.IsType<ProcessorExecutionStatus>(result.Value.Execution);
        Assert.Equal("retry_wait", execution.Phase);
        Assert.Equal("Timeout", execution.Reason);
        Assert.Equal("retry_processing", execution.NextAction);
        Assert.Equal(next, execution.RetryAt);
        Assert.Equal(now, execution.Since);
        Assert.Equal(2, execution.Failures);
        Assert.Equal(6, execution.AttemptLimit);
        Assert.Equal(0, store.Writes);
    }

    /// <summary>Provides one built-in contract with source-generated metadata for all registered components.</summary>
    [Fact]
    public void ShouldRegisterStatusOnceWithReflectionFreeJsonGivenEveryComponent()
    {
        // Arrange
        var services = Services(new StatusCheckpointStore());
        _ = services.AddPortia()
            .AddProjector<GlobalStatusProjector, IProjectionStore>(new CheckpointIdentity("projection", GlobalStatusProjector.Source))
            .AddReactor<GlobalStatusReactor>("reaction", GlobalStatusReactor.Source);

        // Act
        using var provider = services.BuildServiceProvider();

        // Assert
        Assert.Single(provider.GetServices<RequestHandlerRegistration>(),
            item => item.RequestType == typeof(GetProcessorStatus));
        Assert.Single(provider.GetServices<RequestAuthorizerRegistration>(),
            item => item.ScopeType == typeof(IProcessorStatusRequest));
        Assert.Single(provider.GetServices<RequestTransportRegistration>(),
            item => item.RequestType == typeof(GetProcessorStatus));
        var options = provider.GetRequiredKeyedService<JsonSerializerOptions>(PortiaServiceKeys.Json);
        var request = new GetProcessorStatus("projection", "tenant-a");
        var json = JsonSerializer.Serialize(request, options);
        Assert.Equal(request, JsonSerializer.Deserialize<GetProcessorStatus>(json, options));
        var status = new ProcessorStatus("projection", "projector", "tenant-a", "stream://tenant-a/events/*", null,
            new EventStreamProgress(new EventCursor("checkpoint"), new EventCursor("head"), 3, false,
                DateTimeOffset.UtcNow));
        Assert.Equal(status,
            JsonSerializer.Deserialize<ProcessorStatus>(JsonSerializer.Serialize(status, options), options));
    }

    static ServiceCollection Services(StatusCheckpointStore store)
    {
        var services = new ServiceCollection();
        _ = services.AddScoped<IProjectionStore>(_ => store);
        _ = services.AddSingleton<IProjectionCheckpointStore>(store);
        _ = services.AddPortia().AddRequestAuthorizer<ProcessorScopeAuthorizer>(AuthorizationStage.ResourceAccess);
        _ = services.AddSingleton<IConfiguration>(Configuration());
        return services;
    }

    static IConfiguration Configuration(string? role = AdministratorRole) => new ConfigurationBuilder()
        .AddInMemoryCollection(role is null
            ? []
            : new Dictionary<string, string?> { ["PORTIA_SYSTEM_ADMIN_ROLE"] = role })
        .Build();

    static async ValueTask<Result<ProcessorStatus>> SendAsync(
        IServiceProvider provider,
        GetProcessorStatus request,
        string actorScope = "global"
    )
    {
        await using var scope = provider.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<IRequestBus>()
            .SendAsync(request, SystemAdminActor(actorScope));
    }

    static ClaimsPrincipal SystemAdminActor(string scope = "global", string role = AdministratorRole)
    {
        var actor = ProcessorScopeAuthorizer.Actor(scope: scope);
        ((ClaimsIdentity)actor.Identity!).AddClaim(new Claim(ClaimTypes.Role, role));
        return actor;
    }

    sealed class StatusCheckpointStore : IProjectionStore, IProjectionCheckpointStore, IConditionalProjectionCheckpointStore
    {
        readonly Dictionary<CheckpointIdentity, ProjectionCheckpoint> _checkpoints = [];
        internal List<CheckpointIdentity> Reads { get; } = [];
        internal int Writes { get; private set; }
        internal Exception? CheckpointError { get; init; }

        internal void Set(CheckpointIdentity identity, string cursor) =>
            _checkpoints[identity] = new ProjectionCheckpoint(new EventCursor(cursor));

        public ValueTask<ProjectionCheckpoint> LoadCheckpointAsync(
            CheckpointIdentity identity,
            CancellationToken ct = default
        )
        {
            ct.ThrowIfCancellationRequested();
            Reads.Add(identity);

            if (CheckpointError is { } error)
                return ValueTask.FromException<ProjectionCheckpoint>(error);

            return ValueTask.FromResult(_checkpoints.GetValueOrDefault(identity));
        }

        public ValueTask<ProjectionCheckpoint> LoadAsync(CheckpointIdentity identity, CancellationToken ct = default) =>
            LoadCheckpointAsync(identity, ct);

        public ValueTask<IProjectionBatch> BeginAsync(ProjectionBatchContext context, CancellationToken ct = default)
        {
            Writes++;
            throw new InvalidOperationException("Status inspection must not begin processing.");
        }

        public ValueTask SaveAsync(
            CheckpointIdentity identity,
            ProjectionCheckpoint checkpoint,
            CancellationToken ct = default
        )
        {
            Writes++;
            throw new InvalidOperationException("Status inspection must not change progress.");
        }

        ValueTask IConditionalProjectionCheckpointStore.SaveAsync(
            CheckpointIdentity identity,
            ProjectionCheckpoint expected,
            ProjectionCheckpoint checkpoint,
            CancellationToken ct
        )
        {
            ct.ThrowIfCancellationRequested();
            throw new InvalidOperationException("Status inspection must not change progress.");
        }
    }

    sealed class StatusBootstrapHandler : IBootstrapHandler
    {
        public ValueTask<Result> HandleAsync(CancellationToken ct) => ValueTask.FromResult(Result.Success);
    }

    internal sealed class GlobalStatusProjector : IProjectorHandler<ValueChanged>
    {
        public GlobalStatusProjector(IProjectionStore store) => ArgumentNullException.ThrowIfNull(store);

        public static EventStreamPattern Source { get; } = EventStreamPattern.ForPattern("global", "events");

        public ValueTask<Result> HandleAsync(IProjectorContext<ValueChanged> context, CancellationToken ct) =>
            ValueTask.FromResult(Result.Success);
    }

    internal sealed class TenantStatusProjector : IProjectorHandler<ValueChanged>
    {
        public TenantStatusProjector(IProjectionStore store) => ArgumentNullException.ThrowIfNull(store);

        public static EventStreamPattern TenantSource { get; } = EventStreamPattern.ForTenant("events");

        public ValueTask<Result> HandleAsync(IProjectorContext<ValueChanged> context, CancellationToken ct) =>
            ValueTask.FromResult(Result.Success);
    }

    internal sealed class GlobalStatusReactor : IReactorHandler<ValueChanged>
    {
        public static EventStreamPattern Source { get; } = EventStreamPattern.ForPattern("global", "events");

        public ValueTask<Result> HandleAsync(IReactorContext<ValueChanged> context, CancellationToken ct) =>
            ValueTask.FromResult(Result.Success);
    }

    sealed class StatusProgressReader : IDomainEventProgressReader
    {
        internal EventStreamPattern? Pattern { get; private set; }
        internal EventCursor Position { get; private set; }

        public ValueTask<EventStreamProgress> GetProgressAsync(
            EventStreamPattern pattern,
            EventCursor position,
            CancellationToken ct = default
        )
        {
            ct.ThrowIfCancellationRequested();
            Pattern = pattern;
            Position = position;
            return ValueTask.FromResult(new EventStreamProgress(position, new EventCursor("opaque-head"), 3, false,
                DateTimeOffset.UtcNow));
        }
    }

    sealed class FailingStatusProgressReader(CancellationTokenSource? cancellation = null) : IDomainEventProgressReader
    {
        public ValueTask<EventStreamProgress> GetProgressAsync(
            EventStreamPattern pattern,
            EventCursor position,
            CancellationToken ct = default
        )
        {
            if (cancellation is not null)
            {
                cancellation.Cancel();
                ct.ThrowIfCancellationRequested();
            }

            throw new IOException("private source detail");
        }
    }

    sealed class MismatchedStatusProgressReader : IDomainEventProgressReader
    {
        public ValueTask<EventStreamProgress> GetProgressAsync(
            EventStreamPattern pattern,
            EventCursor position,
            CancellationToken ct = default
        ) => ValueTask.FromResult(new EventStreamProgress(
            new EventCursor("unrelated-position"), new EventCursor("unrelated-head"), 0, true, DateTimeOffset.UtcNow));
    }

    sealed class StatusOwnerProbe(bool? available) : IProcessorOwnerProbe
    {
        public ValueTask<ProcessorOwnerStatus> ObserveAsync(WorkloadIdentity identity, CancellationToken ct)
        {
            if (available is null)
                throw new IOException("private ownership detail");

            return ValueTask.FromResult(new ProcessorOwnerStatus(available, DateTimeOffset.UtcNow, "provider"));
        }
    }

    sealed class UnavailableStatusTenantDirectory : ITenantDirectory
    {
        internal int Reads { get; private set; }

        public IAsyncEnumerable<TenantId> GetActiveTenantsAsync(CancellationToken ct = default)
        {
            Reads++;
            throw new IOException("A status query must not read or update tenant lifecycle progress.");
        }

        public IAsyncEnumerable<TenantLifecycleChange> WatchAsync(CancellationToken ct = default) =>
            throw new InvalidOperationException("A status query must not subscribe to tenant lifecycle changes.");
    }


    /// <summary>Only a live owner can supply retry and failure evidence.</summary>
    [Fact]
    public async Task ShouldOmitHistoricalEvidenceGivenStoppedOwner()
    {
        // Arrange
        var services = Services(new StatusCheckpointStore());
        _ = services.AddPortia().AddReactor<GlobalStatusReactor>("stopped", GlobalStatusReactor.Source);
        await using var provider = services.BuildServiceProvider();
        var runtime = provider.GetRequiredService<ProcessorRuntimeStatusRegistry>();
        var identity = new WorkloadIdentity("stopped");
        var worker = runtime.Start(identity, 3, TimeProvider.System, TestContext.Current.CancellationToken);
        worker.Set("blocked", "Handling", "Timeout", "inspect_and_restart_worker", failures: 3);
        runtime.End(identity, worker);

        // Act
        var result = await SendAsync(provider, new GetProcessorStatus("stopped"));

        // Assert
        Assert.True(result.IsSuccess);
        Assert.NotNull(result.Value.Progress);
        Assert.Null(result.Value.Execution?.Failures);
        Assert.Null(result.Value.Execution?.Reason);
        var options = provider.GetRequiredKeyedService<JsonSerializerOptions>(PortiaServiceKeys.Json);
        var json = JsonSerializer.SerializeToElement(result.Value, options);
        Assert.False(json.TryGetProperty("failure", out _));
        Assert.False(json.TryGetProperty("attempt", out _));
        Assert.False(json.TryGetProperty("repair", out _));
        Assert.False(json.TryGetProperty("journal_observed_at", out _));
        Assert.Equal(TimeSpan.FromSeconds(7), ProcessorStatusTimeouts.OwnerResponse);
    }

    /// <summary>The built-in principal check always precedes the application scope policy.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ShouldCheckRoleBeforeApplicationPolicyGivenEitherRegistrationOrder(bool policyFirst)
    {
        // Arrange
        var store = new StatusCheckpointStore();
        var services = new ServiceCollection();
        var calls = new PolicyCalls();
        _ = services.AddSingleton(calls);
        _ = services.AddSingleton<IProjectionCheckpointStore>(store);
        _ = services.AddSingleton(Configuration());
        var builder = services.AddPortia();

        if (policyFirst)
            _ = builder.AddRequestAuthorizer<RecordingPolicy>(AuthorizationStage.ResourceAccess);

        _ = builder.AddReactor<GlobalStatusReactor>("restricted", GlobalStatusReactor.Source);

        if (!policyFirst)
            _ = builder.AddRequestAuthorizer<RecordingPolicy>(AuthorizationStage.ResourceAccess);

        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        var bus = scope.ServiceProvider.GetRequiredService<IRequestBus>();
        var request = new GetProcessorStatus("restricted");

        // Act
        var ordinary = await bus.SendAsync(request, ProcessorScopeAuthorizer.Actor(), TestContext.Current.CancellationToken);
        var operatorResult = await bus.SendAsync(request, SystemAdminActor(), TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(RequestErrorKind.Forbidden, ordinary.Error!.Kind);
        Assert.Equal(RequestErrorKind.Forbidden, operatorResult.Error!.Kind);
        Assert.Equal(1, calls.Count);
        Assert.Empty(store.Reads);
    }

    internal sealed class PolicyCalls
    {
        internal int Count { get; set; }
    }

    internal sealed class RecordingPolicy(PolicyCalls calls) : IRequestAuthorizer<GetProcessorStatus>
    {
        public ValueTask<Result> AuthorizeAsync(IRequestContext<GetProcessorStatus> context, CancellationToken ct)
        {
            calls.Count++;
            return ValueTask.FromResult(Result.Failure(RequestError.Forbidden("Status access denied.")));
        }
    }
}
