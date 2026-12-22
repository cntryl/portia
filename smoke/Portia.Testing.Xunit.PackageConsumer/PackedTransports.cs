using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Cntryl.Portia;
using Cntryl.Portia.Testing;
using Example.App;
using Microsoft.Extensions.DependencyInjection;

static class PackedTransports
{
    internal static async Task VerifyAsync(PortiaXunitFixture fixture, FitzTestFixture fitz)
    {
        // Arrange
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var ct = deadline.Token;
        await using var test = await fixture.CreateTestAsync(fitz.AddBrokerAsync, ct);
        await using var producer = await test.StartHostAsync<Example.App.Program>("producer", Role("producer"), ct);
        await using var first = await test.StartHostAsync<Example.App.Program>("first", Role("first"), ct);
        await using var second = await test.StartHostAsync<Example.App.Program>("second", Role("second"), ct);
        var firstLog = first.Services.GetRequiredService<PackedDeliveries>();
        var secondLog = second.Services.GetRequiredService<PackedDeliveries>();
        var sender = producer.Services.GetRequiredService<IRemoteRequestSender>();
        var queue = producer.Services.GetRequiredService<IRequestQueuePublisher>();
        var notice = producer.Services.GetRequiredService<INoticeRequestSender>();
        var scheduler = producer.Services.GetRequiredService<IRequestScheduler>();
        var tenant = new TenantId(PackedTransportApplication.TenantName);
        var writer = new ActorAttribution(PackedTransportApplication.Writer, tenant.Value);
        var scheduleActor = new ActorAttribution(PackedTransportApplication.Scheduler, "Portia");
        var rpc = NewMetadata();
        var denied = NewMetadata();
        var queued = NewMetadata();
        var noticed = NewMetadata();
        var direct = NewMetadata();
        var broadcast = NewMetadata();
        var handoff = NewMetadata();
        var schedules = new List<string>();

        try
        {
            // Act
            var reply = await sender.SendAsync<PackedRpc, PackedDelivery>(new PackedRpc(tenant, rpc.RequestId),
                RequestRouteValues.None, PackedTransportApplication.Writer, rpc, ct);
            var refusal = await sender.SendAsync<PackedRpc, PackedDelivery>(new PackedRpc(tenant, denied.RequestId),
                RequestRouteValues.None, PackedTransportApplication.Reader, denied, ct);
            await queue.EnqueueAsync(new PackedWork(tenant, queued.RequestId), RequestRouteValues.None,
                PackedTransportApplication.Writer, queued, ct);
            _ = await ObserveAsync(queued, 1, TimeSpan.FromSeconds(15));

            // A live notice can precede subscription startup. Retry the same fixture identity until observed.
            using (var subscribed = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                subscribed.CancelAfter(TimeSpan.FromSeconds(10));

                try
                {
                    while (Snapshot(noticed).Length == 0)
                    {
                        await notice.PublishAsync(new PackedWork(tenant, noticed.RequestId), RequestRouteValues.None,
                            PackedTransportApplication.Writer, noticed, subscribed.Token);
                        await Task.Delay(100, subscribed.Token);
                    }
                }
                catch (OperationCanceledException failure) when (!ct.IsCancellationRequested)
                {
                    throw new InvalidOperationException("No packed Fitz worker observed the notice before the deadline.", failure);
                }
            }

            var instant = DateTimeOffset.UtcNow;
            var slot = instant.AddMinutes(instant.Second >= 45 ? 2 : 1);
            var cron = FormattableString.Invariant($"{slot.Minute} {slot.Hour} {slot.Day} {slot.Month} *");
            await ScheduleAsync("direct", new RequestScheduleSpec(cron), direct);
            await ScheduleAsync("broadcast", new RequestScheduleSpec(cron, RequestScheduleDeliveryMode.Broadcast), broadcast);
            await ScheduleAsync("handoff", new RequestScheduleSpec(cron) { EnqueueOnFiring = true }, handoff);
            _ = await ObserveAsync(direct, 1, TimeSpan.FromSeconds(100));
            _ = await ObserveAsync(broadcast, 2, TimeSpan.FromSeconds(20));
            _ = await ObserveAsync(handoff, 1, TimeSpan.FromSeconds(20));
            await CancelSchedulesAsync();
            // Count recipients across both workers after the controlled firing's callbacks have drained.
            await Task.Delay(TimeSpan.FromMilliseconds(500), ct);

            // Assert
            if (!reply.IsSuccess || Snapshot(rpc).Length != 1 || reply.Value != Snapshot(rpc).Single())
                throw new InvalidOperationException("The packed RPC result did not match one worker observation.");

            Verify(reply.Value, rpc, writer, nameof(RpcInvocation));

            if (refusal.Error?.Kind != RequestErrorKind.Forbidden || Snapshot(denied).Length != 0)
                throw new InvalidOperationException("The packed RPC worker did not enforce the ordinary authorization refusal.");

            Verify(OneDelivery(queued, "queued work"), queued, writer, nameof(QueueInvocation));

            foreach (var delivery in Snapshot(noticed))
                Verify(delivery, noticed, writer, nameof(NoticeInvocation));

            Verify(OneDelivery(direct, "direct schedule"), direct, scheduleActor, nameof(ScheduleInvocation));
            Verify(OneDelivery(handoff, "queue handoff"), handoff, scheduleActor, nameof(QueueInvocation));
            var broadcastDeliveries = Snapshot(broadcast);

            if (!broadcastDeliveries.Select(delivery => delivery.Host).Order(StringComparer.Ordinal).SequenceEqual(["first", "second"]))
                throw new InvalidOperationException("The packed broadcast schedule did not reach both worker hosts.");

            foreach (var delivery in broadcastDeliveries)
                Verify(delivery, broadcast, scheduleActor, nameof(ScheduleInvocation));

            Console.WriteLine("Packed Fitz RPC, queue, notice, direct and broadcast schedule, and queue handoff passed.");
        }
        finally
        {
            await CancelSchedulesAsync();
        }

        PackedDelivery[] Snapshot(RequestMetadata metadata) =>
            firstLog.Snapshot().Concat(secondLog.Snapshot()).Where(item => item.RequestId == metadata.RequestId).ToArray();

        PackedDelivery OneDelivery(RequestMetadata metadata, string operation)
        {
            var deliveries = Snapshot(metadata);

            if (deliveries.Length != 1)
                throw new InvalidOperationException($"Expected one recipient for {operation}, observed {deliveries.Length}.");

            return deliveries[0];
        }

        ValueTask<PackedDelivery[]> ObserveAsync(RequestMetadata metadata, int recipients, TimeSpan timeout) =>
            PortiaTest.WaitForOutcomeAsync($"packed transport delivery for {metadata.RequestId}",
                _ => ValueTask.FromResult(Snapshot(metadata)), observed => observed.Length >= recipients, timeout, ct);

        async Task ScheduleAsync(string operation, RequestScheduleSpec spec, RequestMetadata metadata)
        {
            var route = await scheduler.ScheduleAsync(new PackedWork(tenant, metadata.RequestId), spec,
                new RequestRouteValues(Operation: operation), RequestActor.CreateSystem(PackedTransportApplication.Scheduler), metadata, ct);
            schedules.Add(route);
        }

        async Task CancelSchedulesAsync()
        {
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(15));

            foreach (var schedule in schedules)
                await scheduler.CancelAsync(schedule, cleanup.Token);

            schedules.Clear();
        }
    }

    static void Verify(PackedDelivery delivery, RequestMetadata expected, ActorAttribution actor, string transport)
    {
        if (delivery.Host is not ("first" or "second") ||
            delivery.Transport != transport || delivery.Tenant != PackedTransportApplication.TenantName || delivery.Actor != actor ||
            delivery.RequestId != expected.RequestId || delivery.CorrelationId != expected.CorrelationId ||
            delivery.CausationId != expected.CausationId)
        {
            throw new InvalidOperationException($"The packed {transport} delivery lost its operation identity or actor: {delivery}.");
        }
    }

    static RequestMetadata NewMetadata() => new(Uuid.CreateVersion4(), Uuid.CreateVersion4(), Uuid.CreateVersion4());

    static PortiaHostOptions Role(string role) => new()
    {
        Settings = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["Example:TransportRole"] = role,
            ["Fitz:ApplicationName"] = "packed-transports"
        }
    };
}
