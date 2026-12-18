using System.Runtime.CompilerServices;
using System.Threading.Channels;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Cntryl.Portia.Consumer;

public sealed class TenantWorkloadConsumerTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ShouldRestartWorkloadUnlessRemovedGivenFaultedWorkloadAndRepeatedAdds(bool removeDuringBackoff)
    {
        // Arrange
        var clock = new ManualClock();
        var directory = new Directory();
        var services = ConsumerHost.CreateServices();
        _ = services.AddSingleton<TimeProvider>(clock);
        _ = services.AddSingleton<ITenantDirectory>(directory);
        _ = services.AddSingleton<State>();
        _ = services.AddScoped<Workload>();
        _ = services.AddPortiaMultiTenantRunner<Workload>();
        await using var provider = ConsumerHost.Build(services);
        var workers = provider.GetServices<IHostedService>().ToArray();
        var worker = workers.SingleOrDefault();
        var effects = provider.GetRequiredService<ConsumerHost.Effects>();
        using var cancellation = new CancellationTokenSource();
        var retryDelay = TimeSpan.Zero;
        var firstScopeCount = 0;
        var firstScopeDisposed = false;
        var itemCountBeforeRemoval = 0;
        var distinctScopeCountBeforeRemoval = 0;

        // Act
        try
        {

            if (worker is not null)
            {
                await worker.StartAsync(TestContext.Current.CancellationToken);
                await effects.WaitForAsync("tenant:acme");
                retryDelay = await clock.WaitForDelayAsync(cancellation.Token);
                firstScopeCount = effects.Scopes.Count;
                firstScopeDisposed = effects.Scopes.FirstOrDefault().Value;

                if (!removeDuringBackoff)
                {
                    clock.Advance(retryDelay);
                    await effects.WaitForAsync("tenant:acme", 2);
                    await directory.PublishAsync(TenantLifecycleChangeKind.Added);
                    await directory.PublishAsync(TenantLifecycleChangeKind.Added);
                }

                itemCountBeforeRemoval = effects.Items.Count;
                distinctScopeCountBeforeRemoval = effects.Items.Select(item => item.ScopeId).Distinct().Count();
                await directory.PublishAsync(TenantLifecycleChangeKind.Removed);
                clock.Advance(TimeSpan.FromDays(1));
            }

        }
        finally
        {
            cancellation.Cancel();

            if (worker is not null)
            {
                await worker.StopAsync(TestContext.Current.CancellationToken);
            }

            (worker as IDisposable)?.Dispose();
        }

        // Assert
        var expectedItems = removeDuringBackoff ? 1 : 2;
        Assert.Single(workers);
        Assert.InRange(retryDelay, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1.5));
        Assert.Equal(1, firstScopeCount);
        Assert.True(firstScopeDisposed);
        Assert.Equal(expectedItems, itemCountBeforeRemoval);
        Assert.Equal(expectedItems, distinctScopeCountBeforeRemoval);
        Assert.Equal(expectedItems, effects.Items.Count);
        Assert.All(effects.Scopes.Values, Assert.True);
    }

    [Fact]
    public async Task ShouldObserveEveryLifecycleChangeGivenTwoWorkloadsSharingDirectory()
    {
        // Arrange
        var clock = new ManualClock();
        var services = ConsumerHost.CreateServices();
        _ = services.AddSingleton<TimeProvider>(clock);
        _ = services.AddSingleton<ITenantDirectory>(provider =>
            TenantDirectoryConsumerTests.CreateDirectory(provider.GetRequiredService<IEventStore>(), clock));
        _ = services.AddSingleton(new State { FailFirst = false });
        _ = services.AddScoped<Workload>();
        _ = services.AddScoped<SecondWorkload>();
        _ = services.AddPortiaMultiTenantRunner<Workload>();
        _ = services.AddPortiaMultiTenantRunner<SecondWorkload>();
        await using var provider = ConsumerHost.Build(services);

        // Act
        var workers = provider.GetServices<IHostedService>().ToArray();

        // Assert
        Assert.Equal(2, workers.Length);
        var effects = provider.GetRequiredService<ConsumerHost.Effects>();
        var store = provider.GetRequiredService<IEventStore>();
        var id = Uuid.CreateVersion4();

        try
        {
            foreach (var worker in workers)
                await worker.StartAsync(TestContext.Current.CancellationToken);

            _ = await clock.WaitForDelayAsync(TestContext.Current.CancellationToken);
            _ = await clock.WaitForDelayAsync(TestContext.Current.CancellationToken);
            await TenantDirectoryConsumerTests.SeedAsync(store, id, 0,
                new TenantDirectoryConsumerTests.Activated("globex"));
            clock.Advance(TimeSpan.FromSeconds(1));
            await effects.WaitForAsync("tenant:globex");
            await effects.WaitForAsync("second:globex");
            _ = await clock.WaitForDelayAsync(TestContext.Current.CancellationToken);
            _ = await clock.WaitForDelayAsync(TestContext.Current.CancellationToken);
            await TenantDirectoryConsumerTests.SeedAsync(store, id, 1,
                new TenantDirectoryConsumerTests.Deactivated("globex"));
            clock.Advance(TimeSpan.FromSeconds(1));
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));

            while (effects.Scopes.Values.Any(disposed => !disposed))
                await Task.Delay(10, timeout.Token);

            Assert.All(effects.Scopes.Values, Assert.True);
            Assert.Equal(2, effects.Items.Count);
        }
        finally
        {
            foreach (var worker in workers)
            {
                await worker.StopAsync(TestContext.Current.CancellationToken);
                (worker as IDisposable)?.Dispose();
            }
        }


        Assert.All(effects.Scopes.Values, Assert.True);
    }

    public sealed class SecondWorkload(IConsumerScope scope, IConsumerEffects effects) : ITenantWorkload
    {
        public async Task RunAsync(TenantId tenantId, CancellationToken ct)
        {
            effects.Record("second:" + tenantId.Value, default, 0, scope.Id);
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
        }
    }

    public sealed class State
    {
        int _attempts;
        public bool FailFirst { get; init; } = true;
        public int NextAttempt() => Interlocked.Increment(ref _attempts);
    }

    public sealed class Workload(State state, IConsumerScope scope, IConsumerEffects effects) : ITenantWorkload
    {
        public async Task RunAsync(TenantId tenantId, CancellationToken ct)
        {
            var attempt = state.NextAttempt();
            effects.Record("tenant:" + tenantId.Value, default, attempt, scope.Id);

            if (state.FailFirst && attempt == 1)
            {
                throw new IOException("Tenant workload failed");
            }


            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
        }
    }

    sealed class Directory : ITenantDirectory
    {
        readonly Channel<(TenantLifecycleChange Change, TaskCompletionSource Done)> _changes =
            Channel.CreateUnbounded<(TenantLifecycleChange, TaskCompletionSource)>();

        public async IAsyncEnumerable<TenantId> GetActiveTenantsAsync(
            [EnumeratorCancellation] CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            await Task.CompletedTask;
            yield return new TenantId("acme");
        }

        public async IAsyncEnumerable<TenantLifecycleChange> WatchAsync(
            [EnumeratorCancellation] CancellationToken ct = default)
        {
            await foreach (var (change, done) in _changes.Reader.ReadAllAsync(ct))
            {
                yield return change;
                _ = done.TrySetResult();
            }
        }

        public async Task PublishAsync(TenantLifecycleChangeKind kind)
        {
            var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            await _changes.Writer.WriteAsync((new TenantLifecycleChange(kind, new TenantId("acme")), done));
            await done.Task.WaitAsync(TimeSpan.FromSeconds(3));
        }
    }
}
