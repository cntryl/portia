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

/// <summary>Initializes a provider's Cassie schema plan once, and waits for an active initialization on disposal.</summary>
sealed class CassieSchemaInitializationCoordinator : IDisposable, IAsyncDisposable
{
    readonly object _gate = new();
    readonly SemaphoreSlim _initialization = new(1, 1);
    readonly CancellationTokenSource _shutdown = new();
    readonly TaskCompletionSource _quiescent = new(TaskCreationOptions.RunContinuationsAsynchronously);
    int _users;
    bool _initialized;
    bool _stopping;
    Task? _disposal;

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

                if (_initialized)
                    return;

                var plan = CassieSchemaPlan.Create(services.GetServices<CassieSchemaRegistration>(),
                    services.GetServices<CassieSchemaRequirement>().Select(static requirement => requirement.Name));
                await database.InitializeAsync(linked.Token).ConfigureAwait(false);

                await using var scope = services.CreateAsyncScope();
                var clock = scope.ServiceProvider.GetService<TimeProvider>() ?? TimeProvider.System;

                foreach (var schema in plan)
                {
                    if (schema.Managed is { } managed)
                    {
                        await CassieManagedSchemaPreparation.PrepareAsync(database, schema.Name, managed, clock, linked.Token)
                            .ConfigureAwait(false);
                    }
                    else if (!database.ReadOnly)
                    {
                        await schema.Initialize!(scope.ServiceProvider, linked.Token).ConfigureAwait(false);
                    }
                }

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
