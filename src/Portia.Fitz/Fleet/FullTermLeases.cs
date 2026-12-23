using System.Collections.Concurrent;

namespace Cntryl.Portia;

/// <summary>
///     Runs work only under leases granted for their full term. When a release or an acquisition fails, this connection
///     can still hold the lease. Fitz grants such a lease again without extending it, so the client could renew it too
///     late, and another worker could start the same work in between.
/// </summary>
sealed class FullTermLeases(ILeaseClient client)
{
    readonly ConcurrentDictionary<string, byte> _uncertain = new(StringComparer.Ordinal);

    internal async Task WithLeaseAsync(
        string route,
        TimeSpan ttl,
        Func<CancellationToken, ValueTask> callback,
        LeaseExecutionOptions? options,
        CancellationToken ct
    )
    {
        try
        {
            if (_uncertain.ContainsKey(route))
            {
                // Taking the lease and releasing it leaves nothing to inherit. Another worker may win it next.
                await client.WithLeaseAsync(route, ttl, static _ => ValueTask.CompletedTask, options, ct).ConfigureAwait(false);
                _ = _uncertain.TryRemove(route, out _);
            }

            await client.WithLeaseAsync(route, ttl, callback, options, ct).ConfigureAwait(false);
        }
        catch (LeaseException ex) when (ex.DomainCode == FitzErrorCodes.LeaseHeld)
        {
            _ = _uncertain.TryRemove(route, out _);
            throw;
        }
        catch
        {
            _uncertain[route] = 0;
            throw;
        }
    }
}
