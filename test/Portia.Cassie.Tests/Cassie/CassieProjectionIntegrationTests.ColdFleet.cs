// The fixture binds native stores to exercise the actual preparation and checkpoint path.
#pragma warning disable PORTIA112
using System.Diagnostics;
using System.Diagnostics.Metrics;
using Microsoft.Extensions.Hosting;

namespace Cntryl.Portia;

public sealed partial class CassieProjectionIntegrationTests
{
    /// <summary>Three workers catch up 270 versioned models and 450 reactors on an empty database.</summary>
    [Fact]
    public async Task ShouldReachReadinessGivenColdFleet()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var cassie = new CassieTestFixture();
        await using var database = new TestResources();
        await cassie.AddDatabaseAsync(database, ct);
        var fleet = "cold-" + Uuid.CreateVersion4();
        var tenants = Enumerable.Range(0, 90).Select(i => new TenantId($"{fleet}-{i}")).ToArray();
        var pattern = EventStreamPattern.ForTenant("accounts");
        var models = Enumerable.Range(0, 3).Select(i => CheckpointIdentity.ForVersion($"model{i}", pattern, 1)).ToArray();
        var identities = tenants.SelectMany(tenant => models.Select(model => model.ComponentName)
            .Concat(Enumerable.Range(0, 5).Select(i => $"reaction{i}"))
            .Select(name => new WorkloadIdentity(name, tenant))).ToArray();
        var received = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var first = await CreateAsync("one");
        await using var second = await CreateAsync("two");
        await using var third = await CreateAsync("three");
        ServiceProvider[] providers = [first, second, third];
        var workers = providers.Select(provider => provider.GetServices<IHostedService>().OfType<PortiaWorkloadService>().Single()).ToArray();
        var registries = providers.Select(provider => provider.GetRequiredService<ProcessorRuntimeStatusRegistry>()).ToArray();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromMinutes(2));
        var token = deadline.Token;
        long ready = 0;
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, owner) =>
        {
            if (instrument.Meter.Name == PortiaTelemetry.SourceName && instrument.Name == "portia.workload.ready")
                owner.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<long>((_, value, tags, _) =>
        {
            foreach (var tag in tags)
            {
                if (tag.Key == "portia.component.name" && tag.Value is string name &&
                    identities.Any(item => item.Name == name))
                {
                    _ = Interlocked.Add(ref ready, value);
                }
            }
        });
        listener.Start();
        var timer = Stopwatch.StartNew();
        var idle = 0;
        var latency = TimeSpan.Zero;
        var cold = TimeSpan.Zero;
        var restart = TimeSpan.Zero;
        var readyBeforeStop = 0L;
        ServiceProvider? replacement = null;

        // Act
        try
        {
            await Task.WhenAll(workers.Select(worker => worker.StartAsync(token)));

            while (!registries.Any(registry => registry.Observe(identities[0]) is not null))
                await Task.Delay(10, token);

            var stream = new EventStreamAddress(tenants[0].Value, "accounts", "one");
            var sent = timer.Elapsed;
            await first.GetRequiredService<IEventStore>().AppendAsync(stream, 0,
                [DomainEventSeed.Attach(new ValueIncremented(7), Uuid.CreateVersion4(), 1)], token);
            await received.Task.WaitAsync(token);
            latency = timer.Elapsed - sent;

            await WaitForReadyAsync();
            cold = timer.Elapsed;
            var replacing = timer.Elapsed;
            await workers[2].StopAsync(token);
            replacement = await CreateAsync("three");
            workers[2] = replacement.GetServices<IHostedService>().OfType<PortiaWorkloadService>().Single();
            registries[2] = replacement.GetRequiredService<ProcessorRuntimeStatusRegistry>();
            await workers[2].StartAsync(token);
            await WaitForReadyAsync();
            restart = timer.Elapsed - replacing;
            readyBeforeStop = Volatile.Read(ref ready);
        }
        finally
        {
            TestContext.Current.TestOutputHelper!.WriteLine(
                $"Ready {ready}, idle {idle}, cold {cold}, first event {latency}, restart {restart}");
            await Task.WhenAll(workers.Select(worker => worker.StopAsync(ct)));

            if (replacement is not null)
                await replacement.DisposeAsync();
        }

        // Assert
        Assert.Equal(720, idle);
        Assert.Equal(720, readyBeforeStop);
        Assert.All(workers, worker => Assert.False(worker.ExecuteTask!.IsFaulted));

        async Task WaitForReadyAsync()
        {
            do
            {
                foreach (var worker in workers)
                {
                    if (worker.ExecuteTask!.IsCompleted)
                        await worker.ExecuteTask;
                }

                idle = identities.Count(id => registries.Any(registry => registry.Observe(id)?.Phase == "idle"));
                await Task.Delay(50, token);
            }
            while (idle < identities.Length || Volatile.Read(ref ready) != identities.Length);
        }

        async Task<ServiceProvider> CreateAsync(string workerId)
        {
            var client = await broker.CreateClientAsync();
            var coordination = await broker.CreateClientAsync();
            var services = new ServiceCollection();
            services.AddSingleton(_ => client);
            services.AddSingleton(_ => coordination);
            services.AddSingleton<ITenantDirectory>(new FixedTenantDirectory(tenants));
            services.AddSingleton<IDomainEventSerializer>(TestJson.DomainSerializer(new DomainEventTypeCatalog()
                .Register<ValueIncremented>(1, "test.value.incremented")));
            services.AddSingleton(received);
            services.AddScoped(provider =>
            {
                var identity = provider.GetRequiredService<WorkloadContext>().Identity;
                var model = models.Single(item => item.ComponentName == identity.Name);
                var table = $"{identity.Name}_{identity.Tenant!.Value.Value.Replace('-', '_')}";
                return new ConcurrentPreparationRepository(provider.GetRequiredService<CassieProjectionDatabase>(),
                    model.BindTenant(identity.Tenant.Value), table, static (_, _) => ValueTask.CompletedTask);
            });
            services.AddPortia().AddCassie(database.Settings["ConnectionStrings:Cassie"])
                .AddFitz(client, fitz => fitz.UseCoordinationClient(coordination).UseFleet(new FleetRunOptions
                {
                    MembershipSelector = $"lease://{fleet}/members/*",
                    WorkerId = workerId,
                    ShardCount = 32
                }).UseKvCheckpoints($"kv://{fleet}/checkpoints/reactions").DisableRequestWorkers())
                .AddTestProjector<ConcurrentPreparationProjector, ConcurrentPreparationRepository>(new ProjectorIdentity(models[0], ProjectionRebuildStrategy.InPlace))
                .AddTestProjector<SecondModel, ConcurrentPreparationRepository>(new ProjectorIdentity(models[1], ProjectionRebuildStrategy.InPlace))
                .AddTestProjector<ThirdModel, ConcurrentPreparationRepository>(new ProjectorIdentity(models[2], ProjectionRebuildStrategy.InPlace))
                .AddReactor<FirstReaction>("reaction0", pattern)
                .AddReactor<SecondReaction>("reaction1", pattern)
                .AddReactor<ThirdReaction>("reaction2", pattern)
                .AddReactor<FourthReaction>("reaction3", pattern)
                .AddReactor<FifthReaction>("reaction4", pattern)
                .AddWorkers();
            var provider = services.BuildServiceProvider();
            _ = provider.GetServices<FitzClient>().ToArray();
            await provider.GetRequiredService<PortiaDependencyStartup>().RunOrJoinAsync(ct);
            return provider;
        }
    }

    internal sealed class SecondModel(ConcurrentPreparationRepository repository) : ConcurrentPreparationProjector(repository);
    internal sealed class ThirdModel(ConcurrentPreparationRepository repository) : ConcurrentPreparationProjector(repository);

    internal class FirstReaction(TaskCompletionSource received) : IReactorHandler<ValueIncremented>
    {
        public ValueTask<Result> HandleAsync(IReactorContext<ValueIncremented> context, CancellationToken ct)
        {
            _ = received.TrySetResult();
            return ValueTask.FromResult(Result.Success);
        }
    }

    internal sealed class SecondReaction(TaskCompletionSource received) : FirstReaction(received);
    internal sealed class ThirdReaction(TaskCompletionSource received) : FirstReaction(received);
    internal sealed class FourthReaction(TaskCompletionSource received) : FirstReaction(received);
    internal sealed class FifthReaction(TaskCompletionSource received) : FirstReaction(received);
}
