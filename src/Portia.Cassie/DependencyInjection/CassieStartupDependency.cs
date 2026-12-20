using System.IO;
using System.Net.Sockets;
using Cntryl.Cassie;
using Cntryl.Cassie.Connection;
using Microsoft.Extensions.DependencyInjection;

namespace Cntryl.Portia;

sealed class CassieStartupDependency(CassieDataSource source) : IStartupDependency
{
    public async ValueTask<StartupDependencyStatus> CheckAsync(CancellationToken ct)
    {
        try
        {
            await using var connection = await source.OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT 1";
            var value = await command.ExecuteScalarAsync(ct).ConfigureAwait(false);
            return value is 1 ? StartupDependencyStatus.Ready : StartupDependencyStatus.PermanentlyFailed;
        }
        catch (Exception ex) when (IsTransient(ex))
        {
            return StartupDependencyStatus.TemporarilyUnavailable;
        }
    }

    internal static async ValueTask<StartupDependencyStatus> PrepareAsync(IServiceProvider services, CancellationToken ct)
    {
        var database = services.GetRequiredService<CassieProjectionDatabase>();

        try
        {
            await database.InitializeAsync(ct).ConfigureAwait(false);
            return StartupDependencyStatus.Ready;
        }
        catch (Exception ex) when (IsTransient(ex) || database.ReadOnly && ex is CassieException { SqlState: "42P01" })
        {
            return StartupDependencyStatus.TemporarilyUnavailable;
        }
    }

    static bool IsTransient(Exception exception) => exception is
        CassieException { IsTransient: true } or SocketException or IOException or TimeoutException;
}
