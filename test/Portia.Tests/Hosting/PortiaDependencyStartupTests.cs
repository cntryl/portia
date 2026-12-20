using Microsoft.Extensions.Hosting;

namespace Cntryl.Portia;

/// <summary>Exercises the shared dependency gate through hosted startup.</summary>
public sealed class PortiaDependencyStartupTests
{
    /// <summary>A required application's schema must be prepared before startup admits work.</summary>
    [Fact]
    public async Task ShouldKeepReadinessClosedGivenSchemaInitializationFails()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var checks = new Checks();
        var launched = Signal();
        var release = Signal();
        using var host = CreateHost(TimeProvider.System, checks, true, portia =>
            portia.RequireDependency<FirstCheck>("projection", async (_, token) =>
            {
                launched.TrySetResult();
                await release.Task.WaitAsync(token);
                throw new InvalidOperationException("schema DDL failed");
            }));
        var startup = host.Services.GetRequiredService<PortiaDependencyStartup>();

        // Act
        var starting = host.StartAsync(ct);
        await launched.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
        var during = startup.IsAcceptingWork;
        release.SetResult();
        var failure = await Record.ExceptionAsync(() => starting.WaitAsync(TimeSpan.FromSeconds(5), ct));

        // Assert
        Assert.False(during);
        Assert.False(startup.IsAcceptingWork);
        Assert.Equal(1, checks.FirstCalls);
        Assert.Contains("projection", Assert.IsType<InvalidOperationException>(failure).Message, StringComparison.Ordinal);
    }

    /// <summary>The application schema initializer runs after the provider prepares its own schema.</summary>
    [Fact]
    public async Task ShouldInitializeProviderBeforeApplicationGivenSharedDependencyName()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var checks = new Checks();
        var order = new List<string>();
        using var host = CreateHost(TimeProvider.System, checks, true, portia =>
        {
            portia.RequireProviderDependency<SecondCheck>("projection", new StartupDependencySetup(InitializeAsync: (_, _) =>
            {
                order.Add("provider");
                return ValueTask.CompletedTask;
            }));
            _ = portia.RequireDependency<FirstCheck>("projection", (_, _) =>
            {
                order.Add("application");
                return ValueTask.CompletedTask;
            });
        });

        // Act
        await host.StartAsync(ct).WaitAsync(TimeSpan.FromSeconds(5), ct);

        // Assert
        Assert.Equal(["provider", "application"], order);
        Assert.Equal(1, checks.FirstCalls);
        Assert.Equal(0, checks.SecondCalls);
    }

    /// <summary>Both checks run each pass and readiness requires the same successful pass.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ShouldRequireOneSuccessfulPassGivenDependenciesRecoverAtDifferentTimes(bool concurrent)
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var clock = new ManualTestClock();
        var secondEntered = Signal();
        var releaseSecond = Signal();
        var fixture = new Checks
        {
            First = async (attempt, token) =>
            {
                await secondEntered.Task.WaitAsync(token);
                return attempt == 2 ? StartupDependencyStatus.TemporarilyUnavailable : StartupDependencyStatus.Ready;
            },
            Second = async (attempt, token) =>
            {
                secondEntered.TrySetResult();
                await releaseSecond.Task.WaitAsync(token);
                return attempt == 1 ? StartupDependencyStatus.TemporarilyUnavailable : StartupDependencyStatus.Ready;
            }
        };
        using var host = CreateHost(clock, fixture, concurrent, portia =>
            portia.RequireDependency<FirstCheck>("first").RequireDependency<SecondCheck>("second"));
        var startup = host.Services.GetRequiredService<PortiaDependencyStartup>();

        // Act
        var starting = host.StartAsync(ct);
        await secondEntered.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
        var during = startup.IsAcceptingWork;
        releaseSecond.SetResult();
        await AdvanceRetryAsync(clock, ct);
        await AdvanceRetryAsync(clock, ct);
        await starting.WaitAsync(TimeSpan.FromSeconds(5), ct);

        // Assert
        Assert.False(during);
        Assert.True(startup.IsAcceptingWork);
        Assert.Equal(3, fixture.FirstCalls);
        Assert.Equal(3, fixture.SecondCalls);
        Assert.Equal(3, fixture.Disposed);
    }

    /// <summary>A permanent result fails immediately while another check still holds its scope.</summary>
    [Fact]
    public async Task ShouldFailFastGivenAnotherCheckHasNotExited()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var entered = Signal();
        var release = Signal();
        var canceled = Signal();
        var fixture = new Checks
        {
            First = async (_, token) =>
            {
                using var registration = token.Register(() => canceled.TrySetResult());
                entered.TrySetResult();
                await release.Task;
                return StartupDependencyStatus.Ready;
            },
            Second = async (_, token) =>
            {
                await entered.Task.WaitAsync(token);
                return StartupDependencyStatus.PermanentlyFailed;
            }
        };
        using var host = CreateHost(new ManualTestClock(), fixture, true, portia =>
            portia.RequireDependency<FirstCheck>("hung").RequireDependency<SecondCheck>("rejected"));

        // Act
        var failure = await Record.ExceptionAsync(() => host.StartAsync(ct).WaitAsync(TimeSpan.FromSeconds(5), ct));
        await canceled.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
        var disposedWhileRunning = fixture.Disposed;
        release.SetResult();
        await fixture.FirstDisposed.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);

        // Assert
        Assert.Contains("rejected", Assert.IsType<InvalidOperationException>(failure).Message, StringComparison.Ordinal);
        Assert.Equal(0, disposedWhileRunning);
        Assert.Equal(1, fixture.Disposed);
    }

    /// <summary>A network-style exception from a provider check retries without failing startup permanently.</summary>
    [Fact]
    public async Task ShouldRetryTransientExceptionGivenDependencyThrowsIOException()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var fixture = new Checks
        {
            First = (attempt, _) => attempt == 1
                ? throw new IOException("temporary provider outage")
                : ValueTask.FromResult(StartupDependencyStatus.Ready)
        };
        using var host = CreateHost(TimeProvider.System, fixture, true, portia =>
            portia.RequireDependency<FirstCheck>("provider"));
        var startup = host.Services.GetRequiredService<PortiaDependencyStartup>();

        // Act
        await host.StartAsync(ct).WaitAsync(TimeSpan.FromSeconds(5), ct);

        // Assert
        Assert.True(startup.IsAcceptingWork);
        Assert.Equal(2, fixture.FirstCalls);
    }

    /// <summary>A provider-owned timeout remains transient when neither startup nor attempt tokens are canceled.</summary>
    [Fact]
    public async Task ShouldRetryTransientExceptionGivenDependencyThrowsTaskCanceledException()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var fixture = new Checks
        {
            First = (attempt, _) => attempt == 1
                ? throw new TaskCanceledException("provider-owned timeout")
                : ValueTask.FromResult(StartupDependencyStatus.Ready)
        };
        using var host = CreateHost(TimeProvider.System, fixture, true, portia =>
            portia.RequireDependency<FirstCheck>("provider"));
        var startup = host.Services.GetRequiredService<PortiaDependencyStartup>();

        // Act
        await host.StartAsync(ct).WaitAsync(TimeSpan.FromSeconds(5), ct);

        // Assert
        Assert.True(startup.IsAcceptingWork);
        Assert.Equal(2, fixture.FirstCalls);
    }

    /// <summary>The deadline names the hung dependency and retry never overlaps the original attempt.</summary>
    [Fact]
    public async Task ShouldNamePendingDependencyGivenAnAttemptIgnoresItsTimeout()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var clock = new ManualTestClock();
        var entered = Signal();
        var canceled = Signal();
        var release = Signal();
        var fixture = new Checks
        {
            First = async (_, token) =>
            {
                using var registration = token.Register(() => canceled.TrySetResult());
                entered.TrySetResult();
                await release.Task;
                return StartupDependencyStatus.Ready;
            }
        };
        using var host = CreateHost(clock, fixture, true, portia =>
            portia.RequireDependency<FirstCheck>("hung"));

        // Act
        var starting = host.StartAsync(ct);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);

        _ = await clock.WaitForDelayAsync(ct);
        _ = await clock.WaitForDelayAsync(ct);

        clock.Advance(TimeSpan.FromSeconds(5));
        await canceled.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
        await AdvanceRetryAsync(clock, ct);
        _ = await NextRetryAsync(clock, ct);
        clock.Advance(TimeSpan.FromSeconds(60));
        var failure = await Record.ExceptionAsync(() => starting.WaitAsync(TimeSpan.FromSeconds(5), ct));
        var disposedWhileRunning = fixture.Disposed;
        release.SetResult();
        await fixture.FirstDisposed.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);

        // Assert
        var deadline = Assert.IsType<TimeoutException>(failure);
        Assert.Contains("hung", deadline.Message, StringComparison.Ordinal);
        Assert.Equal(1, fixture.FirstCalls);
        Assert.Equal(0, disposedWhileRunning);
        Assert.Equal(1, fixture.Disposed);
    }

    /// <summary>A positive final attempt cannot admit work when shutdown is already requested.</summary>
    [Fact]
    public async Task ShouldKeepAdmissionClosedGivenShutdownRacesTheFinalCheck()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        using var host = CreateHost(new ManualTestClock(), new Checks(), true, portia =>
            portia.RequireDependency<StopsHostCheck>("shutting-down"));
        var startup = host.Services.GetRequiredService<PortiaDependencyStartup>();

        // Act
        var failure = await Record.ExceptionAsync(() => host.StartAsync(ct).WaitAsync(TimeSpan.FromSeconds(5), ct));
        var admitted = await startup.WaitForAdmissionAsync(ct);

        // Assert
        Assert.IsAssignableFrom<OperationCanceledException>(failure);
        Assert.False(admitted);
        Assert.False(startup.IsAcceptingWork);
    }

    /// <summary>A transient provider preparation failure rechecks readiness before running application setup once.</summary>
    [Fact]
    public async Task ShouldRetryProviderPreparationGivenTheProviderDropsAfterACheck()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var clock = new ManualTestClock();
        var fixture = new Checks();
        var preparations = 0;
        var initializations = 0;
        using var host = CreateHost(clock, fixture, true, portia =>
            portia.RequireProviderDependency<FirstCheck>("provider", new StartupDependencySetup(
                PrepareAsync: (_, _) => ValueTask.FromResult(Interlocked.Increment(ref preparations) == 1
                    ? StartupDependencyStatus.TemporarilyUnavailable : StartupDependencyStatus.Ready),
                InitializeAsync: (_, _) =>
                {
                    _ = Interlocked.Increment(ref initializations);
                    return ValueTask.CompletedTask;
                })));

        // Act
        var starting = host.StartAsync(ct);
        await AdvanceRetryAsync(clock, ct);
        await starting.WaitAsync(TimeSpan.FromSeconds(5), ct);

        // Assert
        Assert.Equal(2, fixture.FirstCalls);
        Assert.Equal(2, preparations);
        Assert.Equal(1, initializations);
    }

    /// <summary>Application setup failures are surfaced without replay or credential-bearing exception messages.</summary>
    [Fact]
    public async Task ShouldFailStartupGivenApplicationInitializationThrows()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var calls = 0;
        using var host = CreateHost(new ManualTestClock(), new Checks(), true, portia =>
            portia.RequireProviderDependency<FirstCheck>("provider", new StartupDependencySetup(InitializeAsync: (_, _) =>
            {
                _ = Interlocked.Increment(ref calls);
                throw new IOException("example-secret");
            })));

        // Act
        var failure = await Record.ExceptionAsync(() => host.StartAsync(ct).WaitAsync(TimeSpan.FromSeconds(5), ct));

        // Assert
        var error = Assert.IsType<InvalidOperationException>(failure);
        Assert.Contains("provider", error.Message, StringComparison.Ordinal);
        Assert.Contains(nameof(IOException), error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("example-secret", error.ToString(), StringComparison.Ordinal);
        Assert.Equal(1, calls);
    }

    static IHost CreateHost(TimeProvider clock, Checks checks, bool concurrent, Action<PortiaBuilder> configure)
    {
        var builder = Host.CreateApplicationBuilder();
        builder.Services.AddSingleton<TimeProvider>(clock);
        builder.Services.AddSingleton(checks);
        builder.Services.Configure<HostOptions>(options => options.ServicesStartConcurrently = concurrent);
        configure(builder.Services.AddPortia());
        return builder.Build();
    }

    static async Task AdvanceRetryAsync(ManualTestClock clock, CancellationToken ct) =>
        clock.Advance(await NextRetryAsync(clock, ct));

    static async Task<TimeSpan> NextRetryAsync(ManualTestClock clock, CancellationToken ct)
    {
        TimeSpan delay;
        do
        {
            delay = await clock.WaitForDelayAsync(ct);
        }
        while (delay > TimeSpan.FromSeconds(2));

        return delay;
    }

    static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    sealed class Checks
    {
        internal Func<int, CancellationToken, ValueTask<StartupDependencyStatus>> First { get; init; } =
            static (_, _) => ValueTask.FromResult(StartupDependencyStatus.Ready);
        internal Func<int, CancellationToken, ValueTask<StartupDependencyStatus>> Second { get; init; } =
            static (_, _) => ValueTask.FromResult(StartupDependencyStatus.Ready);
        internal TaskCompletionSource FirstDisposed { get; } = Signal();
        internal int FirstCalls;
        internal int SecondCalls;
        internal int Disposed;
    }

    sealed class FirstCheck(Checks checks) : IStartupDependency, IAsyncDisposable
    {
        public ValueTask<StartupDependencyStatus> CheckAsync(CancellationToken ct) =>
            checks.First(Interlocked.Increment(ref checks.FirstCalls), ct);

        public ValueTask DisposeAsync()
        {
            _ = Interlocked.Increment(ref checks.Disposed);
            checks.FirstDisposed.TrySetResult();
            return ValueTask.CompletedTask;
        }
    }

    sealed class SecondCheck(Checks checks) : IStartupDependency
    {
        public ValueTask<StartupDependencyStatus> CheckAsync(CancellationToken ct) =>
            checks.Second(Interlocked.Increment(ref checks.SecondCalls), ct);
    }

    sealed class StopsHostCheck(IHostApplicationLifetime lifetime) : IStartupDependency
    {
        public ValueTask<StartupDependencyStatus> CheckAsync(CancellationToken ct)
        {
            lifetime.StopApplication();
            return ValueTask.FromResult(StartupDependencyStatus.Ready);
        }
    }
}
