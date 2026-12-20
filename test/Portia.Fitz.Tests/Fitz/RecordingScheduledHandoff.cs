using System.Collections.Concurrent;

namespace Cntryl.Portia;

sealed class RecordingScheduledHandoff : IScheduledRequestQueueHandoff
{
    readonly ConcurrentQueue<ScheduledRequestQueueDelivery> _deliveries = new();

    internal IReadOnlyList<ScheduledRequestQueueDelivery> Deliveries => _deliveries.ToArray();

    internal Task FirstDelivery => _firstDelivery.Task;

    readonly TaskCompletionSource _firstDelivery = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public ValueTask EnqueueAsync(ScheduledRequestQueueDelivery delivery, CancellationToken ct = default)
    {
        _deliveries.Enqueue(delivery);
        _firstDelivery.TrySetResult();
        return ValueTask.CompletedTask;
    }

    internal static ServiceProvider CreateProvider(IScheduledRequestActorValidator validator, RecordingScheduledHandoff handoff) =>
        new ServiceCollection().AddSingleton(validator).AddSingleton<IScheduledRequestQueueHandoff>(handoff).BuildServiceProvider();
}
