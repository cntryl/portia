namespace Cntryl.Portia.Consumer;

/// <summary>Records which worker currently owns a leased reactor and how many ran at once.</summary>
public sealed class Probe
{
    readonly Lock _gate = new();
    int _active;
    int _created;
    int _disposed;
    int _maximumActive;
    string? _owner;

    public int Active => Read(ref _active);

    public int Created => Read(ref _created);

    public int Disposed => Read(ref _disposed);

    public int MaximumActive => Read(ref _maximumActive);

    public string? Owner
    {
        get
        {
            lock (_gate)
                return _owner;
        }
    }

    internal void Create() => _ = Interlocked.Increment(ref _created);

    internal void Dispose() => _ = Interlocked.Increment(ref _disposed);

    internal void Enter(string worker)
    {
        lock (_gate)
        {
            _active++;
            _maximumActive = Math.Max(_maximumActive, _active);
            _owner = worker;
        }
    }

    internal void Exit()
    {
        lock (_gate)
        {
            _owner = null;
            _active--;
        }
    }

    static int Read(ref int value) => Volatile.Read(ref value);
}

public sealed class ProbeReactor : IReactorHandler<Deposited>, IDisposable
{
    readonly Probe _probe;
    readonly string _worker;

    public ProbeReactor(string worker, Probe probe)
    {
        _worker = worker;
        _probe = probe;
        probe.Create();
    }

    public static EventStreamPattern Source { get; } = EventStreamPattern.ForPattern("application-fleet", "events");

    public void Dispose() => _probe.Dispose();

    public async ValueTask<Result> HandleAsync(IReactorContext<Deposited> context, CancellationToken ct)
    {
        _probe.Enter(_worker);

        try
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
        }
        finally
        {
            _probe.Exit();
        }

        return Result.Success;
    }
}
