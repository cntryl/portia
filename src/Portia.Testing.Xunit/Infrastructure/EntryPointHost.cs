using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Cntryl.Portia.Testing;

/// <summary>Runs the real entry point and tracks its lifetime even if startup is canceled.</summary>
sealed class EntryPointHost
{
    readonly EntryPointServices _services = new();
    readonly Task<IHost> _building;
    readonly Task _entryPoint;
    IHostApplicationLifetime? _lifetime;
    CancellationToken _applicationStopping;

    internal EntryPointHost(Assembly assembly, string[] args, Action<IHostBuilder> configure)
    {
        var exited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _entryPoint = exited.Task;

        // Keep the listener attached through a late build so the startup guard still gets installed.
        var factory = HostFactoryResolver.ResolveHostFactory(assembly, Timeout.InfiniteTimeSpan,
                          stopApplication: false,
                          configureHostBuilder: builder =>
                          {
                              var host = (IHostBuilder)builder;
                              configure(host);
                              _ = host.UseServiceProviderFactory(_services);
                              _ = host.ConfigureServices(services => services.AddSingleton<IHostedService>(_services));
                          },
                          entrypointCompleted: error =>
                          {
                              if (error is null)
                                  exited.TrySetResult();
                              else
                                  exited.TrySetException(error);
                          })
                      ?? throw new InvalidOperationException($"Assembly '{assembly.GetName().Name}' has no entry point.");
        _building = Task.Run(() => (IHost)factory(args));
    }

    internal async Task<IHost> WaitForStartAsync(CancellationToken ct)
    {
        var host = await _building.WaitAsync(ct).ConfigureAwait(false);
        var lifetime = host.Services.GetRequiredService<IHostApplicationLifetime>();
        _lifetime = lifetime;
        _applicationStopping = lifetime.ApplicationStopping;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = lifetime.ApplicationStarted.Register(() => started.TrySetResult());
        var first = await Task.WhenAny(started.Task, _entryPoint).WaitAsync(ct).ConfigureAwait(false);

        if (first == started.Task && !_applicationStopping.IsCancellationRequested)
            return host;

        await _entryPoint.WaitAsync(ct).ConfigureAwait(false);
        throw new InvalidOperationException("The application's entry point returned before its host became available.");
    }

    internal void AbandonStartup() => _services.AbandonStartup();

    internal async Task StopAsync(AsyncServiceScope? scope)
    {
        var started = scope.HasValue;
        List<Exception> failures = [];
        var stoppedOnItsOwn = _entryPoint.IsCompleted || _applicationStopping.IsCancellationRequested;
        var scopeDisposed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        if (started)
            _services.HoldRootUntilScopeDisposes(scopeDisposed.Task);

        try
        {
            var host = await _building.ConfigureAwait(false);

            if (!stoppedOnItsOwn && !_entryPoint.IsCompleted)
            {
                // A crashed host can dispose its root provider before the entry point returns.
                // Use the lifetime obtained at startup instead of resolving from that provider again.
                var lifetime = _lifetime ?? host.Services.GetRequiredService<IHostApplicationLifetime>();
                stoppedOnItsOwn = lifetime.ApplicationStopping.IsCancellationRequested;

                if (!stoppedOnItsOwn)
                    lifetime.StopApplication();
            }
        }
        catch (Exception error)
        {
            if (started && !_entryPoint.IsCompleted)
                failures.Add(error);
        }

        if (scope is { } opened)
        {
            try
            {
                // Scoped cleanup can depend on ApplicationStopping. Keep the root provider alive
                // until the scope has drained, while allowing application shutdown to proceed.
                await opened.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception error)
            {
                failures.Add(error);
            }
            finally
            {
                scopeDisposed.TrySetResult();
            }
        }

        // Run/RunAsync disposes the host before the entry point returns. Never release the
        // environment before that return, including builds or hosted starts that ignored cancellation.
        try
        {
            await _entryPoint.ConfigureAwait(false);
        }
        catch (Exception error)
        {
            if (started)
            {
                failures.Add(new InvalidOperationException(stoppedOnItsOwn
                    ? "The application stopped before the test ended."
                    : "The application failed while stopping.", error));
            }
        }

        await _services.WaitForBackgroundServicesAsync().ConfigureAwait(false);

        if (_services.StartupCleanupFailure is { } cleanup)
            failures.Add(new InvalidOperationException("The application failed while stopping after a startup failure.", cleanup));

        if (started && stoppedOnItsOwn && failures.Count == 0)
            failures.Add(new InvalidOperationException("The application stopped before the test ended."));

        TestCleanup.ThrowIfFailed(failures);
    }
}
