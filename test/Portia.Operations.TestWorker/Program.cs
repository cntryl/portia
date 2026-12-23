using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Cntryl.Fitz;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Cntryl.Portia;

// Child process controlled by OperationalDurabilityIntegrationTests against its isolated broker.
static partial class Program
{
    const string Realm = "portia-durability";
    const string Route = "kv://qualification/portia/checkpoints";
    static readonly EventStreamPattern Pattern = EventStreamPattern.ForPattern(Realm, "source");
    const string Processor = "durability-reactor";

    static async Task Main(string[] args)
    {
        var mode = args[0];

        if (mode == "fleet")
        {
            await RunFleetAsync(args[1]);
            return;
        }

        if (mode == "large-fleet")
        {
            await RunLargeFleetAsync(args[1], int.Parse(args[2], System.Globalization.CultureInfo.InvariantCulture),
                int.Parse(args[3], System.Globalization.CultureInfo.InvariantCulture));
            return;
        }

        if (mode.StartsWith("filter-", StringComparison.Ordinal))
        {
            await RunFilteringAsync(args);
            return;
        }

        var signal = args[1];
        await using var client = new FitzClient(new ClientConfig(new Uri(
            Environment.GetEnvironmentVariable("FITZ_TEST_ENDPOINT") ?? "ws://127.0.0.1:24090/ws")));
        await client.ConnectWhenReadyAsync(new ConnectWhenReadyOptions(TimeSpan.FromSeconds(20)));
        var events = new FitzEventStore(client.Stream, new JsonDomainEventSerializer(new DomainEventTypeCatalog()
            .Register<Changed>(1, "portia.durability.changed"), [], DurabilityJsonContext.Default.Options));
        var builder = Host.CreateApplicationBuilder();
        builder.Services.AddSingleton<IEventStore>(events);
        builder.Services.AddSingleton(new Control(mode, signal));
        builder.Services.AddPortia().AddFitz(client, fitz => fitz.DisableRequestWorkers()
                .UseFleet(new FleetRunOptions
                {
                    MembershipSelector = "lease://qualification/portia-members/*",
                    LeaseTtl = TimeSpan.FromSeconds(4)
                })
                .UseKvCheckpoints(Route, KvDurability.Sync))
            .AddReactor<DurabilityReactor>(Processor, Pattern,
                options => options.PollInterval = TimeSpan.FromMilliseconds(20)).AddWorkers();

        if (mode is "hold-completion" or "hold-save")
            AddCompletionGate(builder.Services, client.Kv, mode == "hold-save", signal);

        using var host = builder.Build();
        await RunCompletionAsync(host, events, signal, mode is "resume-completion" or "resume-save");
    }

    static async Task UntilAsync(Func<Task<bool>> ready)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(40));

        while (!await ready())
            await Task.Delay(20, deadline.Token);
    }

    static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }

    internal sealed record Control(string Mode, string? Signal);

    [Discriminator("portia.durability.changed")]
    internal sealed record Changed(int Value) : DomainEvent;

    internal sealed class DurabilityReactor(IEventStore events, Control control) : IBatchReactorHandler<Changed>
    {
        public async ValueTask<Result> HandleAsync(IReadOnlyList<IReactorContext<Changed>> contexts, CancellationToken ct)
        {
            foreach (var context in contexts)
            {
                var result = await ReactAsync(context, ct);

                if (!result.IsSuccess)
                    return result;
            }

            return Result.Success;
        }

        async ValueTask<Result> ReactAsync(IReactorContext<Changed> context, CancellationToken ct)
        {
            if (control.Mode == "resume-completion" && context.Trigger.Value == 1)
            {
                await WriteCompletionSignalAsync(control.Signal!, "previous source replayed", ct);
                return Result.Failure(RequestError.Validation("The successor replayed a committed source."));
            }

            var id = context.CreateEffectId("effect");
            var stream = new EventStreamAddress(Realm, "effects", id.ToString());
            var exists = false;

            await foreach (var existing in events.ReadAsync(stream, 0, ct))
            {
                Require(((Changed)existing.Event).Value == context.Trigger.Value,
                    "Stable effect identity changed content.");
                exists = true;
            }


            if (!exists)
            {
                var effect = new Changed(context.Trigger.Value);
                effect.AttachMetadata(new DomainEventMetadata(id, id, 1, context.StartedAt));
                await events.AppendAsync(stream, 0, [effect], ct);
            }

            return Result.Success;
        }
    }
}

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(Program.Changed))]
sealed partial class DurabilityJsonContext : JsonSerializerContext;
