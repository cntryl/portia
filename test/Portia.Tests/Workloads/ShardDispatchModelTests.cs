using System.Collections.Concurrent;

namespace Cntryl.Portia;

/// <summary>Random membership, failures, wakeups and waits must keep the dispatcher's guarantees.</summary>
public sealed class ShardDispatchModelTests
{
    static readonly TimeSpan Bound = TimeSpan.FromSeconds(10);

    /// <summary>
    ///     Each owned key runs one pass at a time, keeps getting turns, and ends once. Every slot comes back.
    /// </summary>
    /// <param name="seed">Selects the random sequence.</param>
    /// <param name="slots">The number of worker slots.</param>
    /// <param name="cleanup">The longest cleanup, in milliseconds. Keys rejoin and shards stop during a long one.</param>
    [Theory]
    [InlineData(1, 1, 0)]
    [InlineData(2, 1, 0)]
    [InlineData(3, 2, 0)]
    [InlineData(4, 3, 0)]
    [InlineData(5, 8, 0)]
    [InlineData(6, 2, 0)]
    [InlineData(7, 2, 20)]
    [InlineData(8, 8, 20)]
    public async Task ShouldKeepGuaranteesGivenRandomWork(int seed, int slots, int cleanup)
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        using var owner = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var random = new Random(seed);
        var gate = new WorkerAdmission(slots, TimeProvider.System,
            dependencyCapacities: [new WorkerDependencyCapacity("scarce", 1)]);
        var keys = Enumerable.Range(0, 30).Select(index => new WorkloadIdentity($"key-{index}")).ToArray();
        var membership = new WorkloadPartition(keys, keys.Contains);
        var live = new ConcurrentDictionary<WorkloadIdentity, int>();
        var turns = new ConcurrentDictionary<WorkloadIdentity, int>();
        var wakes = new ConcurrentDictionary<WorkloadIdentity, Action>();
        var violations = new ConcurrentQueue<string>();
        var created = 0;
        var ended = 0;
        var dispatcher = new ShardDispatch(gate.Turns, TimeProvider.System, TimeSpan.FromMilliseconds(5));

        // Act
        var run = dispatcher.RunAsync(() => Volatile.Read(ref membership), Create, owner.Token);

        for (var round = 0; round < 60; round++)
        {
            var kept = keys.Where((_, index) => index < 10 || random.Next(3) != 0).ToHashSet();
            Volatile.Write(ref membership, new WorkloadPartition([.. kept], kept.Contains));

            foreach (var key in keys.Where(_ => random.Next(4) == 0))
            {
                if (wakes.TryGetValue(key, out var wake))
                    wake();
            }

            await Task.Delay(random.Next(1, 12), ct);
        }

        Volatile.Write(ref membership, new WorkloadPartition(keys, keys.Contains));
        turns.Clear();
        var served = await Record.ExceptionAsync(() => WaitUntilAsync(() => keys.All(key => turns.GetValueOrDefault(key) >= 3), ct));
        await owner.CancelAsync();
        await run.WaitAsync(Bound, ct);
        var free = Enumerable.Range(0, slots).Select(_ => gate.Turns.EnterAsync(false, ct)).ToArray();

        // Assert
        Assert.Empty(violations);
        Assert.Null(served);
        Assert.Equal(created, ended);
        Assert.All(free, slot => Assert.True(slot.IsCompletedSuccessfully));
        Assert.Equal(0, gate.ObserveWorker().InFlight);
        Assert.Equal(0, gate.ObserveWorker().Queued);

        ShardDispatch.Assignment Create(WorkloadIdentity key, Action wake, CancellationToken ownership)
        {
            _ = Interlocked.Increment(ref created);

            if (live.AddOrUpdate(key, 1, static (_, count) => count + 1) != 1)
                violations.Enqueue($"{key.Name} has two assignments");

            wakes[key] = wake;
            var index = Array.IndexOf(keys, key);
            string[] dependencies = (index % 3) switch { 0 => ["scarce"], 1 => ["plenty"], _ => [] };
            var turn = new DispatchTurn(gate, dependencies);
            var running = 0;
            var closed = 0;
            var assignment = new ShardDispatch.Assignment(async (woken, token) =>
            {
                if (Interlocked.Increment(ref running) != 1)
                    violations.Enqueue($"{key.Name} ran two passes at once");

                try
                {
                    using var permit = await turn.WaitAsync(gate.EnterAsync(dependencies, woken, token));

                    if (gate.ObserveWorker().InFlight > slots)
                        violations.Enqueue("The worker exceeded its limit");

                    if (index % 7 == 0)
                        _ = turn.TryPrepare();

                    await Task.Delay(index % 5, token);
                    _ = turns.AddOrUpdate(key, 1, static (_, count) => count + 1);
                    return new ShardDispatch.Schedule(TimeSpan.FromMilliseconds(index % 4 * 5), WakeOnCommit: index % 2 == 0);
                }
                finally
                {
                    _ = Interlocked.Decrement(ref running);
                }
            }, async saveTime =>
            {
                if (Interlocked.Increment(ref closed) != 1)
                    violations.Enqueue($"{key.Name} ended twice");

                await Task.Delay(index % 4 * cleanup / 3);
                _ = live.AddOrUpdate(key, 0, static (_, count) => count - 1);
                _ = Interlocked.Increment(ref ended);
            });
            return assignment with { Turn = turn };
        }
    }

    static async Task WaitUntilAsync(Func<bool> condition, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(Bound);

        while (!condition())
            await Task.Delay(2, deadline.Token);
    }
}
