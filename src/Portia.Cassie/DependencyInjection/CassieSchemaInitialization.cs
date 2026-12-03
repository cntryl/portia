using System.Runtime.ExceptionServices;
using Microsoft.Extensions.DependencyInjection;

namespace Cntryl.Portia;

/// <summary>Initializes the same Cassie schema plan used by hosted application startup.</summary>
public static class CassieSchemaInitialization
{
    /// <summary>Validates dependencies and initializes metadata and application schemas in order.</summary>
    /// <param name="services">The application's root service provider.</param>
    /// <param name="ct">Cancels schema initialization.</param>
    /// <returns>A task that completes when all registered schemas are ready.</returns>
    public static async ValueTask InitializeCassieSchemasAsync(this IServiceProvider services, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(services);
        var database = services.GetRequiredService<CassieProjectionDatabase>();
        var coordinator = services.GetRequiredService<CassieSchemaInitializationCoordinator>();
        await coordinator.InitializeAsync(services, database, ct).ConfigureAwait(false);
    }
}

/// <summary>Shares one initialized Cassie schema plan across host service providers.</summary>
/// <remarks>Share an instance only among providers for the same database, checkpoint table,
/// and schema registrations. The owner must keep it alive until every provider has stopped.</remarks>
public sealed class CassieSchemaInitializationCoordinator : IDisposable, IAsyncDisposable
{
    readonly object _gate = new();
    readonly SemaphoreSlim _initialization = new(1, 1);
    readonly CancellationTokenSource _shutdown = new();
    readonly TaskCompletionSource _quiescent = new(TaskCreationOptions.RunContinuationsAsynchronously);
    int _users;
    bool _initialized;
    bool _stopping;
    Task? _disposal;
    string? _connectionString;
    string? _checkpointTable;
    CassieSchemaRegistration[]? _registrations;

    /// <summary>Creates an unbound schema initialization coordinator.</summary>
    public CassieSchemaInitializationCoordinator()
    {
    }

    internal async ValueTask InitializeAsync(IServiceProvider services, CassieProjectionDatabase database, CancellationToken ct)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_stopping, this);
            _users++;
        }

        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _shutdown.Token);
            await _initialization.WaitAsync(linked.Token).ConfigureAwait(false);

            try
            {
                lock (_gate)
                    ObjectDisposedException.ThrowIf(_stopping, this);

                var plan = CassieSchemaPlan.Create(services.GetServices<CassieSchemaRegistration>(),
                    services.GetServices<CassieSchemaRequirement>().Select(static requirement => requirement.Name));

                var registrations = plan.OrderBy(static registration => registration.Name, StringComparer.Ordinal).ToArray();
                EnsureBoundTo(database, registrations);

                if (_initialized)
                {
                    await database.UseInitializedMetadataAsync(linked.Token).ConfigureAwait(false);
                    return;
                }

                await database.InitializeAsync(linked.Token).ConfigureAwait(false);

                await using (var scope = services.CreateAsyncScope())
                {
                    foreach (var schema in plan)
                        await schema.Initialize(scope.ServiceProvider, linked.Token).ConfigureAwait(false);
                }

                _connectionString = database.DataSource.ConnectionString;
                _checkpointTable = database.CheckpointTable;
                _registrations = registrations;
                _initialized = true;
            }
            finally
            {
                _initialization.Release();
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && _shutdown.IsCancellationRequested)
        {
            throw new ObjectDisposedException(nameof(CassieSchemaInitializationCoordinator));
        }
        finally
        {
            lock (_gate)
            {
                _users--;

                if (_stopping && _users == 0)
                    _quiescent.TrySetResult();
            }
        }
    }

    // Only a successful initialization binds the coordinator; a failed plan must not block a later valid one.
    void EnsureBoundTo(CassieProjectionDatabase database, CassieSchemaRegistration[] registrations)
    {
        if (_registrations is null)
            return;

        if (!string.Equals(_connectionString, database.DataSource.ConnectionString, StringComparison.Ordinal)
            || !string.Equals(_checkpointTable, database.CheckpointTable, StringComparison.Ordinal)
            || _registrations.Length != registrations.Length)
            throw new InvalidOperationException("The Cassie schema coordinator is already bound to a different database or schema plan.");

        for (var index = 0; index < registrations.Length; index++)
        {
            var previous = _registrations[index];
            var current = registrations[index];

            if (!string.Equals(previous.Name, current.Name, StringComparison.Ordinal)
                || !string.Equals(previous.Contract, current.Contract, StringComparison.Ordinal)
                || !previous.Initialize.Equals(current.Initialize)
                || !previous.Dependencies.SequenceEqual(current.Dependencies, StringComparer.Ordinal))
                throw new InvalidOperationException("The Cassie schema coordinator is already bound to a different database or schema plan.");
        }
    }

    /// <summary>Cancels new initialization and waits for active callers to finish.</summary>
    /// <returns>A task that completes when the coordinator is no longer in use.</returns>
    public ValueTask DisposeAsync()
    {
        GC.SuppressFinalize(this);

        lock (_gate)
        {
            if (_disposal is null)
            {
                _stopping = true;

                if (_users == 0)
                    _quiescent.TrySetResult();

                _disposal = Task.Run(DisposeCoreAsync);
            }

            return new ValueTask(_disposal);
        }
    }

    /// <summary>Cancels new initialization and waits for active callers to finish.</summary>
    public void Dispose()
    {
        DisposeAsync().AsTask().GetAwaiter().GetResult();
        GC.SuppressFinalize(this);
    }

    async Task DisposeCoreAsync()
    {
        Exception? failure = null;

        try
        {
            _shutdown.Cancel();
        }
        catch (Exception ex)
        {
            failure = ex;
        }

        await _quiescent.Task.ConfigureAwait(false);
        _shutdown.Dispose();
        _initialization.Dispose();

        if (failure is not null)
            ExceptionDispatchInfo.Capture(failure).Throw();
    }
}
