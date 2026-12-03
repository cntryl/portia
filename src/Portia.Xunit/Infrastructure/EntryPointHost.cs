using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Cntryl.Portia.Testing;

/// <summary>Runs an application's real entry point and exposes the host it builds.</summary>
/// <remarks>The entry point keeps running after the host is built, so it maps endpoints and starts
/// the host itself, as <c>WebApplicationFactory</c> does. Stopping requests application shutdown
/// and waits for the entry point to return.</remarks>
sealed class EntryPointHost : IHost, IAsyncDisposable
{
    readonly IHost _host;
    readonly IHostApplicationLifetime _lifetime;
    readonly Task _entryPoint;

    EntryPointHost(IHost host, Task entryPoint)
    {
        _host = host;
        _lifetime = host.Services.GetRequiredService<IHostApplicationLifetime>();
        _entryPoint = entryPoint;
    }

    public IServiceProvider Services => _host.Services;

    internal static async Task<EntryPointHost> CreateAsync(
        Assembly assembly,
        string[] args,
        Action<IHostBuilder> configure,
        TimeSpan timeout
    )
    {
        var exited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var factory = Microsoft.Extensions.Hosting.HostFactoryResolver.ResolveHostFactory(assembly, timeout,
                          stopApplication: false,
                          configureHostBuilder: builder => configure((IHostBuilder)builder),
                          entrypointCompleted: error =>
                          {
                              if (error is null)
                                  exited.TrySetResult();
                              else
                                  exited.TrySetException(error);
                          })
                      ?? throw new InvalidOperationException($"Assembly '{assembly.GetName().Name}' has no entry point.");

        // The resolver blocks until the entry point builds its host.
        var host = await Task.Run(() => (IHost)factory(args)).ConfigureAwait(false);
        return new EntryPointHost(host, exited.Task);
    }

    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        using (_lifetime.ApplicationStarted.Register(() => started.TrySetResult()))
        {
            var first = await Task.WhenAny(started.Task, _entryPoint).WaitAsync(cancellationToken).ConfigureAwait(false);

            if (first == started.Task)
                return;
        }

        await _entryPoint.ConfigureAwait(false);
        throw new InvalidOperationException("The application's entry point returned before its host started.");
    }

    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        // A failed entry point has already stopped and disposed its host; its failure was reported by startup.
        if (_entryPoint.IsCompleted)
            return;

        _lifetime.StopApplication();
        await _entryPoint.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        // The entry point disposes its own host when it returns; dispose here only if it never did.
        if (_entryPoint.IsCompleted)
            return;

        if (_host is IAsyncDisposable asynchronous)
            await asynchronous.DisposeAsync().ConfigureAwait(false);
        else
            _host.Dispose();
    }

    public void Dispose() => DisposeAsync().AsTask().GetAwaiter().GetResult();
}
