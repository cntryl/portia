namespace Cntryl.Portia.Testing.Xunit;

sealed class ManagedServiceLeaseControl(TestResourceLease<ManagedServicePair> lease, TimeSpan timeout) : ITestServiceControl
{
    readonly Lock _gate = new();
    Task _tail = Task.CompletedTask;
    Task? _release;
    bool _released;

    public ValueTask RestartAsync(string service, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(service);
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_released, this);
            _tail = RestartAfterAsync(_tail, service, ct);
            return new ValueTask(WaitForRestartAsync(_tail, service, ct));
        }
    }

    async Task WaitForRestartAsync(Task restart, string service, CancellationToken ct)
    {
        try
        {
            await restart.WaitAsync(timeout, ct).ConfigureAwait(false);
        }
        catch (TimeoutException error)
        {
            throw new TimeoutException($"Timed out restarting '{service}'; its lease remains held until the restart stops.", error);
        }
    }

    async Task RestartAfterAsync(Task previous, string service, CancellationToken ct)
    {
        await Task.Yield();

        try
        {
            await previous.ConfigureAwait(false);
        }
        catch (Exception)
        {
            // A failed earlier restart does not authorize overlapping this one.
        }

        ct.ThrowIfCancellationRequested();
        await lease.Resource.RestartAsync(service, ct).ConfigureAwait(false);
    }

    internal ValueTask ReleaseAsync()
    {
        lock (_gate)
        {
            _released = true;
            return new ValueTask(_release ??= ReleaseAfterAsync(_tail));
        }
    }

    async Task ReleaseAfterAsync(Task previous)
    {
        await Task.Yield();

        try
        {
            await previous.ConfigureAwait(false);
        }
        catch (Exception)
        {
            // The pair is destroyed even when a restart failed.
        }

        await lease.DisposeAsync().ConfigureAwait(false);
    }
}
