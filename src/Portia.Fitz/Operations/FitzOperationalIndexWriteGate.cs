namespace Cntryl.Portia;

sealed class FitzOperationalIndexWriteGate
{
    readonly object _sync = new();
    Task _tail = Task.CompletedTask;

    internal async ValueTask<Lease> EnterAsync(CancellationToken ct)
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task previous;

        lock (_sync)
        {
            previous = _tail;
            _tail = release.Task;
        }

        try
        {
            await previous.WaitAsync(ct).ConfigureAwait(false);
            return new Lease(release);
        }
        catch
        {
            _ = ReleaseWhenAvailableAsync(previous, release);
            throw;
        }
    }

    static async Task ReleaseWhenAvailableAsync(Task previous, TaskCompletionSource release)
    {
        await previous.ConfigureAwait(false);
        release.TrySetResult();
    }

    internal readonly struct Lease(TaskCompletionSource release) : IDisposable
    {
        public void Dispose() => release.TrySetResult();
    }
}
