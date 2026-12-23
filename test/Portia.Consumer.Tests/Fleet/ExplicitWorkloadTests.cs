using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Cntryl.Portia.Consumer;

public sealed class ExplicitWorkloadTests
{
    [Fact]
    public async Task ShouldRunOwnedPartitionGivenACustomPartitionCoordinator()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var services = ConsumerHost.CreateServices();
        var coordinator = new ApplicationPartitionCoordinator();
        _ = services.AddSingleton<IWorkloadPartitionCoordinator>(coordinator);
        _ = services.AddPortia().AddReactor<FirstReactor>("first-reactor", FirstReactor.Source).AddWorkers();
        await using var provider = services.BuildServiceProvider();
        var worker = Assert.Single(provider.GetServices<IHostedService>().OfType<BackgroundService>());

        // Act
        await worker.StartAsync(ct);
        WorkloadPartition owned;

        try
        {
            owned = await coordinator.Started.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
        }
        finally
        {
            await worker.StopAsync(ct);
        }

        // Assert
        Assert.Equal(new WorkloadIdentity("first-reactor"), Assert.Single(owned.Keys));
        Assert.True(coordinator.Drained);
    }

    sealed class ApplicationPartitionCoordinator : IWorkloadPartitionCoordinator
    {
        internal TaskCompletionSource<WorkloadPartition> Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal bool Drained { get; private set; }
        public TimeSpan ReconciliationInterval => TimeSpan.FromMilliseconds(10);

        public async Task RunPartitionsAsync(
            Func<IReadOnlyCollection<WorkloadIdentity>> workloads,
            Func<Func<WorkloadPartition>, WorkloadOwnership, Task> run,
            CancellationToken ct = default
        )
        {
            var keys = workloads().ToHashSet();
            var owned = new WorkloadPartition(keys, keys.Contains);
            var execution = run(() => owned, new WorkloadOwnership(ct));
            _ = Started.TrySetResult(owned);
            await execution;
            Drained = true;
        }
    }

    [Fact]
    public void ShouldActivateDeclaredWorkloadsGivenApplicationWhenAddingWorkers()
    {
        // Arrange
        var services = new ServiceCollection();

        // Act
        _ = services.AddPortia()
            .AddReactor<FirstReactor>("first-reactor", FirstReactor.Source)
            .AddWorkers();

        // Assert
        Assert.Equal(2, services.Count(service => service.ServiceType == typeof(IHostedService)));
        _ = Assert.Single(services, service => service.ServiceType == typeof(IHostedService)
                                               && service.ImplementationType?.Name == "PortiaWorkloadService");
    }

    [Fact]
    public async Task ShouldFailVisiblyGivenCoordinatorThatCompletesUnexpectedly()
    {
        // Arrange
        var services = ConsumerHost.CreateServices();
        _ = services.AddSingleton<IWorkloadCoordinator, CompletedCoordinator>();
        _ = services.AddPortia().AddReactor<FirstReactor>("first-reactor", FirstReactor.Source).AddWorkers();

        // Act
        await using var provider = services.BuildServiceProvider();

        // Assert
        var worker = Assert.Single(provider.GetServices<IHostedService>().OfType<BackgroundService>());
        await worker.StartAsync(TestContext.Current.CancellationToken);

        try
        {
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                worker.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
            Assert.Contains("coordinator", error.Message, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            await worker.StopAsync(TestContext.Current.CancellationToken);
        }
    }

    [Fact]
    public async Task ShouldFailStartGivenNoCoordinatorWhenStartingWorkers()
    {
        // Arrange
        var services = ConsumerHost.CreateServices();
        _ = services.AddPortia().AddReactor<FirstReactor>("first-reactor", FirstReactor.Source).AddWorkers();

        // Act
        await using var provider = services.BuildServiceProvider();

        // Assert
        var worker = Assert.Single(provider.GetServices<IHostedService>().OfType<BackgroundService>());

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => worker.StartAsync(TestContext.Current.CancellationToken));

        Assert.Contains(nameof(IWorkloadCoordinator), error.Message, StringComparison.Ordinal);
        Assert.Contains(nameof(PortiaBuilder.UseSingleProcessWorkloads), error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ShouldFailStartGivenTwoCoordinatorsWhenStartingWorkers()
    {
        // Arrange
        var services = ConsumerHost.CreateServices();
        _ = services.AddSingleton<IWorkloadCoordinator, CompletedCoordinator>();
        _ = services.AddPortia().AddReactor<FirstReactor>("first-reactor", FirstReactor.Source)
            .UseSingleProcessWorkloads().AddWorkers();

        // Act
        await using var provider = services.BuildServiceProvider();

        // Assert
        var worker = Assert.Single(provider.GetServices<IHostedService>().OfType<BackgroundService>());

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => worker.StartAsync(TestContext.Current.CancellationToken));

        Assert.Contains("exactly one", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ShouldRegisterSingleProcessCoordinatorGivenOptInWhenUsingSingleProcessWorkloads()
    {
        // Arrange
        var services = new ServiceCollection();

        // Act
        _ = services.AddPortia().UseSingleProcessWorkloads();

        // Assert
        var descriptor = Assert.Single(services, item => item.ServiceType == typeof(IWorkloadCoordinator));
        using var provider = services.BuildServiceProvider();
        _ = Assert.IsType<SingleProcessWorkloadCoordinator>(provider.GetRequiredService<IWorkloadCoordinator>());
        Assert.Equal(ServiceLifetime.Singleton, descriptor.Lifetime);
    }

    [Fact]
    public void ShouldDeclareSameWorkloadsGivenDifferentInfrastructureRegistrationOrder()
    {
        // Arrange
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            { ["Endpoint"] = "ws://127.0.0.1:1/ws", ["ApplicationName"] = "registration-test" }).Build();

        // Act
        var registrations = new List<(int Workloads, int Coordinators)>();

        foreach (var infrastructureFirst in new[] { true, false })
        {
            var services = new ServiceCollection();

            if (infrastructureFirst)
            {
                _ = services.AddPortia().AddFitz(configuration);
            }


            var portia = services.AddPortia().AddWorkers();
            _ = portia.AddTestProjector<FirstProjector>("first-projector", FirstProjector.TenantSource);
            _ = portia.AddTestProjector<SecondProjector>("second-projector", SecondProjector.Source);

            if (!infrastructureFirst)
            {
                _ = services.AddPortia().AddFitz(configuration);
            }


            registrations.Add((services.Count(item => item.ServiceType == typeof(WorkloadRegistration)),
                services.Count(item => item.ServiceType == typeof(IWorkloadPartitionCoordinator))));
        }

        // Assert

        Assert.All(registrations, registration =>
        {
            Assert.Equal(2, registration.Workloads);
            Assert.Equal(1, registration.Coordinators);
        });
        Assert.DoesNotContain(typeof(PortiaFitzBuilder).GetMethods(),
            method => method.Name is "AddProjector" or "AddReactor");
        Assert.DoesNotContain(typeof(PortiaBuilder).Assembly.GetExportedTypes(),
            type => type.Name.Contains("Module", StringComparison.Ordinal));
    }

    [Fact]
    public void ShouldRegisterWorkloadsGivenMixedScopesWithoutFitz()
    {
        // Arrange
        var services = new ServiceCollection();

        // Act
        var portia = services.AddPortia()
            .AddTestProjector<FirstProjector>("first-projector", FirstProjector.TenantSource)
            .AddTestProjector<SecondProjector>("second-projector", SecondProjector.Source)
            .AddReactor<FirstReactor>("first-reactor", FirstReactor.TenantSource);

        // Assert
        var workloads = services.Where(service => service.ServiceType == typeof(WorkloadRegistration))
            .Select(service => Assert.IsType<WorkloadRegistration>(service.ImplementationInstance)).ToArray();
        Assert.Equal(3, workloads.Length);
        Assert.Equal(WorkloadScope.PerTenant,
            workloads.Single(item => item.ComponentType == typeof(FirstProjector)).Scope);
        Assert.Equal(WorkloadScope.Global,
            workloads.Single(item => item.ComponentType == typeof(SecondProjector)).Scope);
        Assert.DoesNotContain(services, service => service.ServiceType == typeof(IHostedService)
                                                   && service.ImplementationType is not null
                                                   && typeof(BackgroundService).IsAssignableFrom(
                                                       service.ImplementationType));
        _ = portia.AddTestProjector<FirstProjector>("first-projector", FirstProjector.TenantSource);
        Assert.Equal(3, services.Count(service => service.ServiceType == typeof(WorkloadRegistration)));
    }

    [Fact]
    public void ShouldRejectRegistrationGivenDuplicateWorkloadWithDifferentFailurePolicy()
    {
        // Arrange
        var services = new ServiceCollection();

        // Act
        var portia = services.AddPortia().AddTestProjector<FirstProjector>("first-projector", FirstProjector.Source,
            options => options.FailureAttemptLimit = 3);

        // Assert
        var exception = Assert.Throws<InvalidOperationException>(() =>
            portia.AddTestProjector<FirstProjector>("first-projector", FirstProjector.Source,
                options => options.FailureAttemptLimit = 4));

        Assert.Contains("Conflicting workload registration", exception.Message, StringComparison.Ordinal);
        _ = Assert.Single(services, service => service.ServiceType == typeof(WorkloadRegistration));
    }

    [Fact]
    public void ShouldPreserveServicesGivenConflictingScopeWhenRegisteringWorkload()
    {
        // Arrange
        var services = new ServiceCollection();
        var portia = services.AddPortia().AddTestProjector<FirstProjector>("first-projector", FirstProjector.TenantSource);

        // Act
        var count = services.Count;

        // Assert
        _ = Assert.Throws<InvalidOperationException>(() =>
            portia.AddTestProjector<FirstProjector>("first-projector", FirstProjector.Source));
        Assert.Equal(count, services.Count);
    }

    sealed class CompletedCoordinator : IWorkloadCoordinator
    {
        public Task RunAsync(
            Func<IReadOnlyCollection<WorkloadIdentity>> workloads,
            Func<WorkloadIdentity, CancellationToken, Task> run,
            CancellationToken ct = default
        ) => Task.CompletedTask;
    }
}
