using System.Runtime.CompilerServices;

namespace Cntryl.Portia;

sealed class TestScheduleClient(ReadOnlyMemory<byte> payload = default, int firingCount = 1) : IScheduleClient
{
    public int SignalAt { get; init; }
    public ReadOnlyMemory<byte>? AfterReconnect { get; init; }
    public Func<CancellationToken, IAsyncEnumerable<ScheduleNotification>>? Script { get; init; }
    public bool Overflow { get; init; }
    public TaskCompletionSource ReadReached { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    int _readCount;
    public ReadOnlyMemory<byte> CreatedBody { get; private set; }
    public int ReadCount => Volatile.Read(ref _readCount);

    public Task<ScheduleSubscription> SubscribeAsync(string selector, CancellationToken ct = default) =>
        Task.FromResult(new ScheduleSubscription(selector, Script?.Invoke(ct) ?? Notifications(selector, ct),
            _ => ValueTask.CompletedTask, Task.CompletedTask));

    public Task<string?> CreateAsync(
        string route,
        string cron,
        ScheduleDeliveryMode mode,
        ReadOnlyMemory<byte> body,
        CancellationToken ct = default
    )
    {
        CreatedBody = body;
        return Task.FromResult<string?>(route);
    }

    public Task CancelAsync(string id, CancellationToken ct = default) => throw new NotSupportedException();

    public Task CreateBatchAsync(IReadOnlyList<ScheduleEntry> entries, CancellationToken ct = default) =>
        throw new NotSupportedException();

    public Task<ScheduleListPage> ListAsync(string? continuation, ulong? limit, CancellationToken ct = default) =>
        throw new NotSupportedException();

    public Task<IReadOnlyList<ScheduleEntry>> ListBySelectorAsync(
        string selector,
        CancellationToken ct = default
    ) => throw new NotSupportedException();

    async IAsyncEnumerable<ScheduleNotification> Notifications(
        string route,
        [EnumeratorCancellation] CancellationToken ct
    )
    {
        await Task.Yield();
        var initial = ReadCount == 0;
        var body = initial ? payload : AfterReconnect ?? payload;

        for (var i = 0; i < firingCount; i++)
        {
            ct.ThrowIfCancellationRequested();

            if (Interlocked.Increment(ref _readCount) == SignalAt)
                _ = ReadReached.TrySetResult();

            yield return new ScheduleNotification(route, body);
        }

        if (initial && Overflow)
            throw new SubscriptionBackpressureException("The live schedule buffer overflowed.");
    }
}
