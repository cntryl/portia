using System.Data.Common;
using System.Text;

namespace Cntryl.Portia;

/// <summary>Safe diagnostic fields for authorized operational inspection.</summary>
public sealed record OperationalFailureDetail(string ExceptionType, string? ProviderCode, string? Message)
{
    internal static OperationalFailureDetail Capture(Exception exception, IOperationalFailureRedactor? redactor = null)
    {
        while (exception is ProcessorFailureException { InnerException: { } cause })
            exception = cause;

        string? code = null;
        string? message = null;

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

        try
        {
            if (redactor?.Redact(exception) is { } redacted)
            {
                var safe = new StringBuilder(Math.Min(redacted.Length, 1024));
                var bytes = 0;
                Span<char> chars = stackalloc char[2];

                foreach (var rune in redacted.EnumerateRunes())
                {
                    bytes += rune.Utf8SequenceLength;

                    if (bytes > 1024)
                        break;

                    safe.Append(chars[..rune.EncodeToUtf16(chars)]);
                }

                message = safe.ToString();
            }
        }
        catch (Exception)
        {
            // A diagnostic extension cannot prevent the original failure from being recorded.
        }

        return new OperationalFailureDetail(exception.GetType().FullName ?? exception.GetType().Name, code, message);
    }
}

/// <summary>Optionally supplies a safe message for an operational failure. Implementations must be thread-safe.</summary>
public interface IOperationalFailureRedactor
{
    /// <summary>Returns a safe message or null. Portia caps the returned message at 1 KiB UTF-8.</summary>
    string? Redact(Exception exception);
}
