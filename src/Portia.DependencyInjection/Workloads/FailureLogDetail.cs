using System.Data.Common;

namespace Cntryl.Portia;

// Failure logs name the exception type and a validated provider code, never the provider's message.
static class FailureLogDetail
{
    internal static (string ExceptionType, string? ProviderCode) Capture(Exception exception)
    {
        while (exception is ProcessorFailureException { InnerException: { } cause })
            exception = cause;

        string? code = null;

        try
        {
            var candidate = (exception as DbException)?.SqlState ?? exception.Data["SqlState"] as string;

            if (candidate is { Length: 5 } && candidate.All(static c => c is >= '0' and <= '9' or >= 'A' and <= 'Z'))
                code = candidate;
        }
        catch (Exception)
        {
            // Provider metadata is optional even when an exception's accessors fail.
        }

        return (exception.GetType().FullName ?? exception.GetType().Name, code);
    }
}
