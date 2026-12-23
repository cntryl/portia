using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Claims;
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
    static readonly OperationalTarget Target = new("durability-reactor", Pattern.ToString(), OperationalScope.Global);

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

        var signal = args.Length > 1 ? args[1] : null;
        var mixedCompletion = mode is "hold-completion" or "resume-completion";
        var journaled = !mixedCompletion || args[2] == "journal";
        await using var client = new FitzClient(new ClientConfig(new Uri(
            Environment.GetEnvironmentVariable("FITZ_TEST_ENDPOINT") ?? "ws://127.0.0.1:24090/ws")));
        await client.ConnectWhenReadyAsync(new ConnectWhenReadyOptions(TimeSpan.FromSeconds(20)));
        var events = new FitzEventStore(client.Stream, new JsonDomainEventSerializer(new DomainEventTypeCatalog()
            .Register<Changed>(1, "portia.durability.changed"), [], DurabilityJsonContext.Default.Options));
        var builder = Host.CreateApplicationBuilder();
        builder.Configuration["PORTIA_SYSTEM_ADMIN_ROLE"] = "qualification-operators";
        builder.Services.AddSingleton<IEventStore>(events);
        builder.Services.AddSingleton(new Control(mode, signal));
        builder.Services.AddSingleton<IOperationalAuthorizer, Policy>();
        builder.Services.AddPortia().AddFitz(client, fitz =>
            {
                _ = fitz.DisableRequestWorkers()
                    .UseFleet(new FleetRunOptions { MembershipSelector = "lease://qualification/portia-members/*" });

                if (journaled)
                    _ = fitz.UseOperations(Route);
                else
                    _ = fitz.UseKvCheckpoints(Route, KvDurability.Sync);
            })
            .AddReactor<DurabilityReactor>(Target.Processor, Pattern,
                options => options.PollInterval = TimeSpan.FromMilliseconds(20)).AddWorkers();

        if (mode == "hold-completion")
            AddCompletionGate(builder.Services, client.Kv, journaled, signal!);

        using var host = builder.Build();

        if (mixedCompletion)
        {
            await RunMixedCompletionAsync(host, events, signal!, waitForRecovery: mode == "resume-completion");
            return;
        }

        var operations = host.Services.GetRequiredService<IPortiaOperations>();
        var actor = new ClaimsPrincipal(new ClaimsIdentity([
            new Claim(ClaimTypes.NameIdentifier, "qualification-operator"),
            new Claim(ClaimTypes.Role, "qualification-operators")
        ], "qualification"));
        var previousOwner = mode == "crash" ? Guid.Parse(args[2]) : Guid.Empty;

        if (mode == "crash")
        {
            var prior = await operations.InspectProcessorAsync(actor, Target);
            Require(prior?.Block is not null && prior.OwnerSession == previousOwner,
                "Expected the previous owner's durable block before starting replacement workers.");
        }


        await host.StartAsync();

        if (mode is "blocked" or "crash")
        {
            // The durable block can be visible before this process acquires the workload. A repair
            // prepared against the previous session would be invalidated by the ownership handoff.
            await UntilAsync(async () =>
                (await operations.InspectProcessorAsync(actor, Target)) is { Block: not null } state
                && (mode != "crash" || state.OwnerSession != previousOwner));

            if (mode == "blocked")
            {
                await File.WriteAllTextAsync(signal!, "durable block");
            }
            else
            {
                var plan = await operations.PreviewRepairAsync(actor, Target);
                _ = await operations.ApproveRepairAsync(actor, Target, plan.Id);
                _ = await operations.ExecuteRepairAsync(actor, Target, plan.Id);
            }


            await Task.Delay(Timeout.InfiniteTimeSpan);
        }
        else if (mode == "interrupt")
        {
            await Task.Delay(Timeout.InfiniteTimeSpan);
        }
        else if (mode == "recover")
        {
            await UntilAsync(async () =>
                (await operations.InspectProcessorAsync(actor, Target))?.Attempts.Any(a => a.Outcome == "committed") ==
                true);
            await File.WriteAllTextAsync(signal!, "recovery checkpoint committed");
            await Task.Delay(Timeout.InfiniteTimeSpan);
        }
        else
        {
            throw new ArgumentException("Unknown qualification mode.");
        }

        await host.StopAsync();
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

    // A batch reactor: one durable attempt covers every event in the committed batch.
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
            if (control.Mode == "blocked" && context.Trigger.Value == 2)
                return Result.Failure(RequestError.Validation("qualification failure"));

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

            if (control.Mode is "crash" or "interrupt" && context.Trigger.Value == 1)
            {
                await File.WriteAllTextAsync(control.Signal!, "effect observed; checkpoint uncommitted", ct);
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            }

            return Result.Success;
        }
    }

    sealed class Policy : IOperationalAuthorizer
    {
        public ValueTask<bool> AuthorizeAsync(
            ClaimsPrincipal actor,
            OperationalScope scope,
            OperationalAccess permission,
            CancellationToken ct = default
        ) =>
            ValueTask.FromResult(scope == OperationalScope.Global && actor.Identity?.IsAuthenticated == true);
    }
}

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(Program.Changed))]
sealed partial class DurabilityJsonContext : JsonSerializerContext;
