using System.Runtime.ExceptionServices;

namespace Cntryl.Portia.Testing;

static class TestCleanup
{
    internal static async ValueTask DisposeAsync(IAsyncDisposable resource, List<Exception> failures)
    {
        try
        {
            await resource.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception error)
        {
            failures.Add(error);
        }
    }

    internal static void ThrowIfFailed(List<Exception> failures)
    {
        if (failures.Count == 1)
            ExceptionDispatchInfo.Throw(failures[0]);

        if (failures.Count > 1)
            throw new AggregateException("Multiple test operations failed.", failures);
    }
}
