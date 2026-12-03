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
    const string EarlyExit = "The application stopped before the test ended.";
    readonly IHost _host;
    readonly IHostApplicationLifetime _lifetime;
    readonly Task _entryPoint;
    bool _started;

    EntryPointHost(IHost host, Task entryPoint)
    {
        _host = host;
        _lifetime = host.Services.GetRequiredService<IHostApplicationLifetime>();
        _entryPoint = entryPoint;
    }

    public IServiceProvider Services => _host.Services;

    /// <summary>Gets how the application ended if it exited on its own after starting, or failed while stopping.</summary>
    internal Exception? UnexpectedExit { get; private set; }

    internal static async Task<EntryPointHost> CreateAsync(
        Assembly assembly,
        string[] args,
        Action<IHostBuilder> configure,
        TimeSpan timeout
    )
    {
        var exited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var abandonment = new AbandonmentGuard();
        // The resolver waits without a limit so a late build is still configured, and so still guarded.
        var factory = Microsoft.Extensions.Hosting.HostFactoryResolver.ResolveHostFactory(assembly, System.Threading.Timeout.InfiniteTimeSpan,
                          stopApplication: false,
                          configureHostBuilder: builder =>
                          {
                              var host = (IHostBuilder)builder;
                              configure(host);
                              _ = host.ConfigureServices(services => services.AddSingleton<IHostedService>(abandonment));
                          },
                          entrypointCompleted: error =>
                          {
                              if (error is null)
                                  exited.TrySetResult();
                              else
                                  exited.TrySetException(error);
                          })
                      ?? throw new InvalidOperationException($"Assembly '{assembly.GetName().Name}' has no entry point.");

        // The resolver blocks until the entry point builds its host or returns.
        var building = Task.Run(() => (IHost)factory(args));
        _ = building.ContinueWith(static task => task.Exception, CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);

        try
        {
            var host = await building.WaitAsync(timeout).ConfigureAwait(false);
            return new EntryPointHost(host, exited.Task);
        }
        catch (TimeoutException ex)
        {
            abandonment.Abandon();
            throw new TimeoutException($"The application did not build its host within {timeout}.", ex);
        }
        catch
        {
            // The entry point keeps running; if it builds a host later, that host must never start.
            abandonment.Abandon();
            throw;
        }
    }

    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        using (_lifetime.ApplicationStarted.Register(() => started.TrySetResult()))
        {
            var first = await Task.WhenAny(started.Task, _entryPoint).WaitAsync(cancellationToken).ConfigureAwait(false);

            if (first == started.Task)
            {
                _started = true;
                return;
            }
        }

        await _entryPoint.ConfigureAwait(false);
        throw new InvalidOperationException("The application's entry point returned before its host started.");
    }

    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        // A startup failure was already reported by StartAsync; an application that stopped on its own after
        // starting was not, and neither was a failure during the shutdown requested here.
        var stoppedOnItsOwn = _started && (_entryPoint.IsCompleted || _lifetime.ApplicationStopping.IsCancellationRequested);

        if (!_entryPoint.IsCompleted)
        {
            _lifetime.StopApplication();
            await Task.WhenAny(_entryPoint).WaitAsync(cancellationToken).ConfigureAwait(false);
        }

        if (stoppedOnItsOwn)
            UnexpectedExit ??= await ObserveExitAsync(EarlyExit).ConfigureAwait(false) ?? new InvalidOperationException(EarlyExit);
        else if (_started)
            UnexpectedExit ??= await ObserveExitAsync("The application failed while stopping.").ConfigureAwait(false);
    }

    async Task<Exception?> ObserveExitAsync(string message)
    {
        try
        {
            await _entryPoint.ConfigureAwait(false);
            return null;
        }
        catch (Exception ex)
        {
            return new InvalidOperationException(message, ex);
        }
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

    /// <summary>Fails host startup, before any hosted service starts, once the fixture has given up on it.</summary>
    sealed class AbandonmentGuard : IHostedLifecycleService
    {
        volatile bool _abandoned;

        internal void Abandon() => _abandoned = true;

        public Task StartingAsync(CancellationToken cancellationToken) =>
            _abandoned
                ? Task.FromException(new OperationCanceledException("The test abandoned this application before it started."))
                : Task.CompletedTask;

        public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task StartedAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task StoppingAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task StoppedAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
