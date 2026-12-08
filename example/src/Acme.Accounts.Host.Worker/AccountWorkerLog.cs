using Microsoft.Extensions.Logging;

namespace Acme.Accounts.Host.Worker;

static partial class AccountWorkerLog
{
    [LoggerMessage(EventId = 1, Level = LogLevel.Information, Message = "Account projection worker started")]
    public static partial void Started(ILogger logger);
}
