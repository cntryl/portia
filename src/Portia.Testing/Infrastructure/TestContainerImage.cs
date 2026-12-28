namespace Cntryl.Portia.Testing;

/// <summary>Resolves a mutable provider tag once for the lifetime of its fixture.</summary>
sealed class TestContainerImage(string reference) : IDisposable
{
    readonly SemaphoreSlim _gate = new(1, 1);

    internal string Reference { get; } = reference;
    internal bool IsLatest { get; } = reference.EndsWith(":latest", StringComparison.Ordinal);
    internal string? Id { get; private set; }

    public void Dispose() => _gate.Dispose();

    internal async Task<bool> TryResolveAsync(Func<CancellationToken, Task<string>> pull, CancellationToken ct)
    {
        if (!IsLatest)
            return false;

        await _gate.WaitAsync(ct).ConfigureAwait(false);

        try
        {
            if (Id is not null)
                return false;

            var id = await pull(ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            Id = id;
            return true;
        }
        finally
        {
            _gate.Release();
        }
    }
}
