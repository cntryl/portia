using Cntryl.Portia.Testing.FixtureWorker;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;

namespace Cntryl.Portia;

/// <summary>Exercises entry-point lifetimes without provider containers.</summary>
public sealed class PortiaAssemblyFixtureTests
{
    /// <summary>The generic fixture assembly can load without provider testing dependencies.</summary>
    [Fact]
    public void ShouldAvoidProviderDependenciesGivenGenericHostFixture()
    {
        // Arrange
        var fixtureAssembly = typeof(PortiaXunitFixture).Assembly;

        // Act
        var references = fixtureAssembly.GetReferencedAssemblies();

        // Assert
        Assert.DoesNotContain(references, reference =>
            reference.Name is "Portia.Cassie" or "Portia.Fitz" or "Portia.Testing.Cassie" or "Portia.Testing.Fitz"
                or "Fitz.Core" or "Fitz.Abstractions" or "Testcontainers");
    }

    /// <summary>Resource settings reach every host and can be overridden per host.</summary>
    [Fact]
    public async Task ShouldApplySettingsGivenResourceAndHostDefaults()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        const string key = "Inventory:Endpoint";
        await using var fixture = new PortiaXunitFixture();
        await using var test = await fixture.CreateTestAsync((resources, _) =>
        {
            resources.AddSetting(key, "resource");
            return ValueTask.CompletedTask;
        }, ct);
        var options = new PortiaHostOptions { Settings = new Dictionary<string, string> { [key] = "host" } };

        // Act
        await using var shared = await test.StartHostAsync<Program>("shared", ct: ct);
        await using var specific = await test.StartHostAsync<Program>("specific", options, ct);

        // Assert
        Assert.Equal("resource", shared.Services.GetRequiredService<IConfiguration>()[key]);
        Assert.Equal("host", specific.Services.GetRequiredService<IConfiguration>()[key]);
    }

    /// <summary>A failed setup disposes owned resources in reverse order and releases the test slot.</summary>
    [Fact]
    public async Task ShouldReleaseResourcesGivenSetupFailure()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var disposed = new List<int>();
        var failure = new InvalidOperationException("Inventory setup failed.");
        await using var fixture = new PortiaXunitFixture(1, TimeSpan.FromSeconds(1));

        // Act
        var error = await Record.ExceptionAsync(() => fixture.CreateTestAsync((resources, token) =>
        {
            _ = resources.Own(new TestResource(() => disposed.Add(1)));
            _ = resources.Own(new TestResource(() => disposed.Add(2)));
            throw failure;
        }, ct).AsTask());

        // Assert
        Assert.Same(failure, error);
        Assert.Equal([2, 1], disposed);
        await using var next = await fixture.CreateTestAsync(ct: ct);
        Assert.Empty(next.Settings);
    }

    sealed class TestResource(Action dispose) : IAsyncDisposable
    {
        public ValueTask DisposeAsync()
        {
            dispose();
            return ValueTask.CompletedTask;
        }
    }

    /// <summary>A stopped Worker can be started again under the same name.</summary>
    [Fact]
    public async Task ShouldRestartWorkerGivenDisposedHost()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var fixture = new PortiaXunitFixture();
        await using var test = await fixture.CreateTestAsync(ct: ct);
        var first = await test.StartHostAsync<Program>("worker", ct: ct);
        var original = first.Services.GetRequiredService<WorkerState>();
        await original.Started.Task.WaitAsync(ct);
        await first.DisposeAsync();

        // Act
        await using var second = await test.StartHostAsync<Program>("worker", ct: ct);
        var restarted = second.Services.GetRequiredService<WorkerState>();
        await restarted.Started.Task.WaitAsync(ct);

        // Assert
        Assert.True(original.Stopped.Task.IsCompletedSuccessfully);
        Assert.NotSame(original, restarted);
        Assert.True(restarted.Started.Task.IsCompletedSuccessfully);
    }

    /// <summary>A failed host build releases its name after cleanup.</summary>
    [Fact]
    public async Task ShouldReleaseNameGivenPartialStartupFailure()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var fixture = new PortiaXunitFixture();
        await using var test = await fixture.CreateTestAsync(ct: ct);
        var options = new PortiaHostOptions
        {
            ConfigureServices = _ => throw new InvalidOperationException("Failed test composition.")
        };

        // Act
        var error = await Record.ExceptionAsync(() => test.StartHostAsync<Program>("worker", options, ct).AsTask());

        // Assert
        Assert.Contains("Failed test composition.", Assert.IsType<InvalidOperationException>(error).Message,
            StringComparison.Ordinal);
        await using var retry = await test.StartHostAsync<Program>("worker", ct: ct);
    }

    /// <summary>A canceled late build keeps its environment permit until the entry point returns.</summary>
    [Fact]
    public async Task ShouldRetainPermitGivenCanceledHostStillBuilding()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var finishBuild = new ManualResetEventSlim();
        var building = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var fixture = new PortiaXunitFixture(1, TimeSpan.FromMinutes(1));
        await using var test = await fixture.CreateTestAsync(ct: ct);
        var options = new PortiaHostOptions
        {
            ConfigureServices = _ =>
            {
                building.TrySetResult();
                finishBuild.Wait(ct);
            }
        };
        var starting = test.StartHostAsync<Program>("worker", options, cancel.Token).AsTask();
        await building.Task.WaitAsync(ct);

        // Act
        Task disposing;
        Task<PortiaTest> next;
        Exception? cancellation;
        bool permitHeld;

        try
        {
            await cancel.CancelAsync();
            cancellation = await Record.ExceptionAsync(() => starting.WaitAsync(TimeSpan.FromSeconds(5), ct));
            disposing = test.DisposeAsync().AsTask();
            next = fixture.CreateTestAsync(ct: ct).AsTask();
            permitHeld = !next.IsCompleted;
        }
        finally
        {
            finishBuild.Set();
        }

        await disposing.WaitAsync(ct);
        await using var recovered = await next.WaitAsync(ct);

        // Assert
        _ = Assert.IsAssignableFrom<OperationCanceledException>(cancellation);
        Assert.True(permitHeld);
    }

    /// <summary>Stopping a Worker keeps the API available.</summary>
    [Fact]
    public async Task ShouldKeepOtherHostRunningGivenWorkerDisposal()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var fixture = new PortiaXunitFixture();
        await using var test = await fixture.CreateTestAsync(ct: ct);
        await using var worker = await test.StartHostAsync<Program>("worker", ct: ct);
        await using var api = await test.StartWebHostAsync<Cntryl.Portia.Testing.FixtureApp.Program>("api", ct: ct);
        using var client = api.CreateClient();

        // Act
        await worker.DisposeAsync();
        using var response = await client.GetAsync("/me", ct);

        // Assert
        Assert.Equal(System.Net.HttpStatusCode.Unauthorized, response.StatusCode);
    }

    /// <summary>The application receives its shutdown signal before the fixture waits for scoped disposal.</summary>
    [Fact]
    public async Task ShouldSignalShutdownGivenScopeWaitingForApplicationStopping()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var fixture = new PortiaXunitFixture();
        await using var test = await fixture.CreateTestAsync(ct: ct);
        await using var worker = await test.StartHostAsync<Program>("worker", new PortiaHostOptions
        {
            ConfigureServices = services => services.AddScoped<StopAwareScope>()
        }, ct);
        var scope = worker.Services.GetRequiredService<StopAwareScope>();

        // Act
        Exception? error;

        try
        {
            error = await Record.ExceptionAsync(() => worker.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2), ct));
        }
        finally
        {
            scope.Release.TrySetResult();
        }

        // Assert
        Assert.Null(error);
        Assert.True(scope.SawApplicationStopping);
    }

    /// <summary>Partial startup cancellation keeps the environment owned until already-started background work drains.</summary>
    [Theory]
    [InlineData(typeof(DrainingBackgroundService), ServiceLifetime.Singleton, false)]
    [InlineData(typeof(DrainingBackgroundService), ServiceLifetime.Transient, false)]
    [InlineData(typeof(ClearingBackgroundService), ServiceLifetime.Singleton, true)]
    [InlineData(typeof(DrainingHostedService), ServiceLifetime.Singleton, false)]
    [InlineData(typeof(DrainingHostedService), ServiceLifetime.Singleton, true)]
    public async Task ShouldRetainEnvironmentGivenCanceledStartupWithBackgroundDrain(
        Type service,
        ServiceLifetime lifetime,
        bool shortShutdownTimeout
    )
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var state = new BackgroundDrainState();
        await using var fixture = new PortiaXunitFixture(1, TimeSpan.FromMinutes(1));
        await using var test = await fixture.CreateTestAsync(ct: ct);
        var options = new PortiaHostOptions
        {
            ConfigureServices = services =>
            {
                services.AddSingleton(state);
                services.Add(ServiceDescriptor.Describe(typeof(IHostedService), service, lifetime));
                services.AddHostedService<PendingStartup>();

                if (shortShutdownTimeout)
                    services.Configure<HostOptions>(host => host.ShutdownTimeout = TimeSpan.FromMilliseconds(1));
            }
        };
        var starting = test.StartHostAsync<Program>("worker", options, cancel.Token).AsTask();

        // Act
        Exception? startup;
        Exception? disposal;
        Task disposing;
        Task<PortiaTest> next;
        bool permitHeld;

        try
        {
            await state.StartupPending.Task.WaitAsync(ct);
            await state.BackgroundStarted.Task.WaitAsync(ct);
            await cancel.CancelAsync();
            startup = await Record.ExceptionAsync(() => starting.WaitAsync(ct));
            await state.Draining.Task.WaitAsync(ct);
            // The service is blocked on ReleaseDrain, so the caller's deadline can expire immediately.
            disposing = test.DisposeAsync().AsTask();
            disposal = await Record.ExceptionAsync(() => disposing.WaitAsync(TimeSpan.Zero, ct));
            next = fixture.CreateTestAsync(ct: ct).AsTask();
            permitHeld = !next.IsCompleted;
        }
        finally
        {
            state.ReleaseDrain.TrySetResult();
        }

        await disposing.WaitAsync(ct);
        await using var recovered = await next.WaitAsync(ct);

        // Assert
        _ = Assert.IsAssignableFrom<OperationCanceledException>(startup);
        _ = Assert.IsType<TimeoutException>(disposal);
        Assert.True(permitHeld);
        Assert.True(state.Drained.Task.IsCompletedSuccessfully);

        if (service == typeof(DrainingHostedService))
            Assert.Equal(1, state.StopCalls);
    }

    /// <summary>An independently stopped entry point reports its failure after relinquishing its host name.</summary>
    [Fact]
    public async Task ShouldReportExitGivenWorkerCrash()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var fixture = new PortiaXunitFixture();
        await using var test = await fixture.CreateTestAsync(ct: ct);
        var worker = await test.StartHostAsync<Program>("worker", new PortiaHostOptions
        {
            Settings = new Dictionary<string, string> { ["TestWorker:FailAfterStart"] = "true" }
        }, ct);
        var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = worker.Services.GetRequiredService<IHostApplicationLifetime>()
            .ApplicationStopped.Register(() => stopped.TrySetResult());
        FailureTrigger.Fail.TrySetResult();
        await stopped.Task.WaitAsync(ct);

        // Act
        var error = await Record.ExceptionAsync(() => worker.DisposeAsync().AsTask());

        // Assert
        Assert.NotNull(error);
        Assert.True(error is InvalidOperationException, error.ToString());
        Assert.Contains("stopped before the test ended", error.Message, StringComparison.Ordinal);
        await using var recovered = await test.StartHostAsync<Program>("worker", ct: ct);
    }

    sealed class StopAwareScope(IHostApplicationLifetime lifetime) : IAsyncDisposable
    {
        internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal bool SawApplicationStopping { get; private set; }

        public async ValueTask DisposeAsync()
        {
            var stopping = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var registration = lifetime.ApplicationStopping.Register(() => stopping.TrySetResult());
            _ = await Task.WhenAny(stopping.Task, Release.Task);
            SawApplicationStopping = lifetime.ApplicationStopping.IsCancellationRequested;
        }
    }

    sealed class BackgroundDrainState
    {
        internal TaskCompletionSource StartupPending { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource BackgroundStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Draining { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource ReleaseDrain { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Drained { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int StopCalls { get; set; }

        internal async Task RunAsync(CancellationToken stoppingToken)
        {
            BackgroundStarted.TrySetResult();

            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                Draining.TrySetResult();
                await ReleaseDrain.Task;
                Drained.TrySetResult();
            }
        }
    }

    class DrainingBackgroundService(BackgroundDrainState state) : BackgroundService
    {
        protected override Task ExecuteAsync(CancellationToken stoppingToken) => state.RunAsync(stoppingToken);
    }

    sealed class ClearingBackgroundService(BackgroundDrainState state) : DrainingBackgroundService(state)
    {
        bool _disposed;

        public override Task? ExecuteTask => _disposed ? null : base.ExecuteTask;

        public override void Dispose()
        {
            _disposed = true;
            base.Dispose();
        }
    }

    sealed class DrainingHostedService(BackgroundDrainState state) : IHostedService
    {
        Task? _run;

        public Task StartAsync(CancellationToken cancellationToken)
        {
            _run = state.RunAsync(cancellationToken);
            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellationToken)
        {
            state.StopCalls++;
            return (_run ?? Task.CompletedTask).WaitAsync(cancellationToken);
        }
    }

    sealed class PendingStartup(BackgroundDrainState state) : IHostedService
    {
        public Task StartAsync(CancellationToken cancellationToken)
        {
            state.StartupPending.TrySetResult();
            return Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
        }

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
