using System.Runtime.ExceptionServices;

namespace Cntryl.Portia;

/// <summary>Stops this host's managed workloads and joins their ownership cleanup.</summary>
public sealed class PortiaWorkerDrain : IDisposable
{
    readonly CancellationTokenSource _request = new();
    readonly TaskCompletionSource<Exception?> _completed = new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal PortiaWorkerDrain()
    {
    }

    internal CancellationToken Token => _request.Token;

    internal void Complete(Exception? failure) => _completed.TrySetResult(failure);

    /// <summary>Drains the worker after host startup while the application's ingress stays available.</summary>
    /// <param name="ct">Cancels the caller's wait.</param>
    /// <returns>A task completing after the worker has joined its coordinator and local ownership cleanup.</returns>
    /// <remarks>Workloads remain drained until the host is restarted. Each call joins the same drain.</remarks>
    public async Task DrainAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        await _request.CancelAsync().WaitAsync(ct).ConfigureAwait(false);
        var failure = await _completed.Task.WaitAsync(ct).ConfigureAwait(false);

        if (failure is not null)
            ExceptionDispatchInfo.Capture(failure).Throw();
    }

    /// <inheritdoc />
    public void Dispose() => _request.Dispose();
}
