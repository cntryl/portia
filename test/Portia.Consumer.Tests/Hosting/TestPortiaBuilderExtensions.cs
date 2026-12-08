using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Cntryl.Portia.Consumer;

/// <summary>Registers typed consumer projectors over the account repository the test host composed.</summary>
static class TestPortiaBuilderExtensions
{
    public static PortiaBuilder AddTestProjector<TProjector>(
        this PortiaBuilder builder,
        string name,
        EventStreamPattern source,
        Action<WorkloadOptions>? configure = null
    )
        where TProjector : class, IProjector
    {
        ArgumentNullException.ThrowIfNull(builder);
        _ = builder.AddProjector<TProjector>(name, source, configure);
        builder.Services.TryAddKeyedScoped<IProjectionStore>(name, static (services, _) =>
            new AccountRepositoryView(services.GetRequiredService<IAccountRepository>()));
        return builder;
    }

    // The container disposes whatever a factory registration returns, which would dispose a repository the
    // test host registered as a singleton when the first workload scope ends. The view is not disposable.
    sealed class AccountRepositoryView(IAccountRepository inner) : IAccountRepository
    {
        public void Add(Uuid aggregateId, int amount, Guid scopeId) => inner.Add(aggregateId, amount, scopeId);

        public ValueTask<ProjectionCheckpoint> LoadCheckpointAsync(
            CheckpointIdentity identity,
            CancellationToken ct = default
        ) => inner.LoadCheckpointAsync(identity, ct);

        public ValueTask<IProjectionBatch> BeginAsync(ProjectionBatchContext context, CancellationToken ct = default) =>
            inner.BeginAsync(context, ct);
    }
}
