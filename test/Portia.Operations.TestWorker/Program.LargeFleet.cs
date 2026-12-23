using System;
using System.Threading;
using System.Threading.Tasks;
using Cntryl.Cassie.Commands;
using Cntryl.Fitz;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Cntryl.Portia;

// Isolated process hosted by LargeApplicationFleetIntegrationTests.
static partial class Program
{
    static async Task RunLargeFleetAsync(string worker, int projections, int reactors)
    {
        var domains = new long[8];
        long saves = 0;
        var settings = new ClientConfig(new Uri("ws://fitz:4090/ws"))
        {
            TransportFactory = config => new RecordingTransport(TransportResolver.Resolve(config with { TransportFactory = null }),
                operation =>
                {
                    _ = Interlocked.Increment(ref domains[Math.Min(operation / 100, domains.Length - 1)]);

                    // The only KV writer in this fixture is the synchronous reactor store.
                    if (operation == 101)
                        _ = Interlocked.Increment(ref saves);
                })
        };
        var builder = Host.CreateApplicationBuilder();
        builder.Logging.AddFilter("Cntryl.Portia", LogLevel.Warning);
        builder.Services.AddSingleton<IDomainEventSerializer>(new JsonDomainEventSerializer(new DomainEventTypeCatalog()
            .Register<Changed>(1, "portia.durability.changed"), [], DurabilityJsonContext.Default.Options));
        builder.Services.AddScoped(provider => new LargeProjectionStore(
            provider.GetRequiredService<CassieProjectionDatabase>(),
            provider.GetRequiredService<WorkloadContext>().Identity.Name));
        builder.Services.AddScoped<ILargeProjection>(provider => provider.GetRequiredService<LargeProjectionStore>());
        _ = builder.Services.AddPortia()
            .AddCassie("Host=cassie;Port=5432;Database=postgres;Username=root;Password=portia-cassie-test;SSL Mode=Disable")
            .AddFitz(settings, fitz => fitz.UseFleet(new FleetRunOptions
            {
                MembershipSelector = "lease://qualification/members/*",
                WorkerId = worker
            }).UseKvCheckpoints(Route, KvDurability.Sync))
            .AddLargeRequestCatalog()
            .AddLargeProcessors(typeof(Changed), projections, reactors)
            .AddWorkers();
        using var host = builder.Build();
        await host.RunAsync();
        Console.WriteLine($"Traffic worker={worker} kv={domains[1]} queue={domains[2]} rpc={domains[3]} " +
            $"lease={domains[4]} notice={domains[5]} stream={domains[6]} syncCheckpointRequests={saves}");
    }

    internal sealed class LargeProjectionStore(CassieProjectionDatabase database, string model)
        : CassieProjectionStore(database, LargeApplication.Projection(model), 1, [model],
            (schema, ct) => PrepareAsync(schema, model, ct)), ILargeProjection
    {
        public async ValueTask AddAsync(int value, CancellationToken ct)
        {
            await using var command = CreateCommand($"UPDATE {model} SET value = value + @amount WHERE id = 1");
            _ = command.Parameters.Add(new CassieParameter { ParameterName = "amount", Value = (long)value });
            _ = await command.ExecuteNonQueryAsync(ct);
        }

        static async ValueTask PrepareAsync(CassieProjectionSchema schema, string model, CancellationToken ct)
        {
            await using var create = schema.CreateCommand($"CREATE TABLE {model} (id INT PRIMARY KEY, value BIGINT NOT NULL)");
            _ = await create.ExecuteNonQueryAsync(ct);
            await using var seed = schema.CreateCommand($"INSERT INTO {model} (id, value) VALUES (1, 0)");
            _ = await seed.ExecuteNonQueryAsync(ct);
        }
    }
}
