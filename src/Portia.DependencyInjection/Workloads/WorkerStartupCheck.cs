using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Cntryl.Portia;

// Refuses to start a worker whose registrations are incomplete or contradict each other.
sealed class WorkerStartupCheck(
    IServiceScopeFactory scopes,
    IServiceProviderIsService available,
    WorkloadRegistration[] registrations,
    BootstrapRegistration[] bootstraps,
    WorkerAdmission passes,
    ILogger? logger)
{
    static readonly Action<ILogger, int, int, Exception?> LogPoolLimit =
        LoggerMessage.Define<int, int>(LogLevel.Warning, new EventId(2005),
            "Worker ceiling {Maximum} exceeds the projection connection pool limit {PoolLimit}");

    internal async Task<WorkerCoordination> RunAsync(
        IEnumerable<IWorkloadCoordinator> workloadCoordinators,
        IEnumerable<IWorkloadPartitionCoordinator> partitionCoordinators,
        CancellationToken ct
    )
    {
        if (registrations.Length != 0)
            Require(typeof(IDomainEventReader));

        if (registrations.Any(item => item.Scope == WorkloadScope.PerTenant) ||
            bootstraps.Any(item => item.Scope == WorkloadScope.PerTenant))
        {
            Require(typeof(ITenantDirectory));
        }

        var coordination = WorkerCoordination.Select(workloadCoordinators, partitionCoordinators);

        if (logger is not null && passes.PoolLimit is { } limit)
            LogPoolLimit(logger, passes.Maximum, limit, null);

        passes.Register(registrations.SelectMany(item => item.Dependencies));

        foreach (var registration in registrations)
        {
            ct.ThrowIfCancellationRequested();
            await using var scope = scopes.CreateAsyncScope();
            var validationIdentity = registration.Scope == WorkloadScope.PerTenant
                ? new WorkloadIdentity(registration.Name, new TenantId("portia-startup-validation"))
                : new WorkloadIdentity(registration.Name);
            scope.ServiceProvider.GetRequiredService<WorkloadContext>()
                .Initialize(validationIdentity, registration.Name);
            var pattern = registration.Descriptor.Pattern(scope.ServiceProvider);
            var valid = registration.Scope == WorkloadScope.PerTenant
                ? pattern.IsTenantTemplate
                : !pattern.IsTenantTemplate;

            if (!valid)
            {
                var expected = registration.Scope == WorkloadScope.PerTenant
                    ? "EventStreamPattern.ForTenant(...)"
                    : "EventStreamPattern.ForPattern(...)";
                throw new InvalidOperationException(
                    $"Workload '{registration.Name}' uses scope '{registration.Scope}' but pattern '{pattern}'. " +
                    $"Use {expected} for this scope.");
            }

            registration.Descriptor.Validate(scope.ServiceProvider, registration.Name, registration.Processing);
        }

        foreach (var registration in bootstraps)
        {
            foreach (var prerequisite in registration.Prerequisites)
            {
                if (!available.IsService(prerequisite))
                {
                    throw new InvalidOperationException(
                        $"Bootstrap '{registration.Name}' requires scoped prerequisite '{prerequisite.Name}'. Register it before activating workers.");
                }
            }
        }

        return coordination;

        void Require(Type type)
        {
            if (!available.IsService(type))
            {
                throw new InvalidOperationException(
                    $"Portia workers require '{type.Name}'. Register its application or infrastructure implementation.");
            }
        }
    }
}
