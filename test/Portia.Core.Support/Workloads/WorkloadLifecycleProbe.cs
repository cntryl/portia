using System.IO;

namespace Cntryl.Portia;

sealed class WorkloadLifecycleDescriptor(
    Func<CancellationToken, ValueTask<ProjectionPassResult>> pass,
    Func<EventStreamPattern>? pattern = null,
    Action? validate = null,
    Func<CancellationToken, ValueTask<ProjectionCheckpoint>>? loadCheckpoint = null, string kind = "projector") : IWorkloadDescriptor
{
    public Type ComponentType => typeof(WorkloadLifecycleDescriptor);
    public string Kind => kind;
    internal ProjectionRunOptions? LastPassOptions { get; private set; }
    public EventStreamPattern? DeclaredPattern { get; init; }
    public CheckpointIdentity? ProjectionIdentity { get; init; }

    public void Bind(IServiceProvider services, WorkloadIdentity identity, string? componentName)
    {
    }

    public EventStreamPattern Pattern(IServiceProvider services) =>
        pattern?.Invoke() ?? EventStreamPattern.ForPattern("test", "events");

    public void Validate(IServiceProvider services, string componentName, ProjectionRunOptions processing) => validate?.Invoke();

    public ValueTask<ProjectionCheckpoint> LoadCheckpoint(
        IServiceProvider services,
        ProjectionRunOptions options,
        CancellationToken ct
    ) => loadCheckpoint?.Invoke(ct) ?? ValueTask.FromResult(ProjectionCheckpoint.Start);

    public ValueTask<ProjectionPassResult> RunPass(
        IServiceProvider services,
        ProjectionRunOptions options,
        ProjectionCheckpoint? checkpoint,
        CancellationToken ct
    )
    {
        LastPassOptions = options;
        return pass(ct);
    }

    public void Register(IServiceCollection services)
    {
    }
}

sealed class WorkloadLifecycleCoordinator : IWorkloadCoordinator
{
    public Task RunAsync(
        Func<IReadOnlyCollection<WorkloadIdentity>> workloads,
        Func<WorkloadIdentity, CancellationToken, Task> run,
        CancellationToken ct = default
    )
        => run(workloads().Single(), ct);
}

sealed class WorkloadLifecycleNotifier(bool throwOnDispose, bool throwOnSubscribe = false) : IDomainEventNotifier
{
    internal IOException CleanupFailure { get; } = new("subscription disposal failed");

    public ValueTask<IDomainEventSubscription> SubscribeAsync(
        EventStreamPattern pattern,
        CancellationToken ct = default
    )
        => throwOnSubscribe
            ? ValueTask.FromException<IDomainEventSubscription>(new IOException("subscription unavailable"))
            : ValueTask.FromResult<IDomainEventSubscription>(new Subscription(this, throwOnDispose));

    sealed class Subscription(WorkloadLifecycleNotifier owner, bool throwOnDispose) : IDomainEventSubscription
    {
        public ValueTask WaitAsync(CancellationToken ct = default) => new(Task.Delay(Timeout.InfiniteTimeSpan, ct));

        public ValueTask DisposeAsync() =>
            throwOnDispose ? ValueTask.FromException(owner.CleanupFailure) : ValueTask.CompletedTask;
    }
}

static class WorkloadLifecycleTestHost
{
    internal static ServiceProvider Create(ITenantDirectory? directory = null)
    {
        var services = new ServiceCollection();
        _ = services.AddPortia();

        if (directory is not null)
            _ = services.AddSingleton(directory);

        _ = services.AddSingleton<IDomainEventReader>(new InMemoryEventStore());
        return services.BuildServiceProvider();
    }

    internal static PortiaWorkloadService Worker(
        ServiceProvider provider,
        WorkloadLifecycleDescriptor descriptor,
        IDomainEventNotifier? notifier = null,
        IWorkloadCoordinator? coordinator = null,
        ITenantDirectory? directory = null
    )
    {
        var registration = new WorkloadRegistration(descriptor, "test",
            directory is null ? WorkloadScope.Global : WorkloadScope.PerTenant,
            options =>
            {
                options.PollInterval = TimeSpan.FromMilliseconds(10);
                options.FailureAttemptLimit = 1;
            });
        return new(provider.GetRequiredService<IServiceScopeFactory>(), [registration],
            provider.GetRequiredService<IServiceProviderIsService>(),
            [coordinator ?? new WorkloadLifecycleCoordinator()], directory, notifier);
    }
}
