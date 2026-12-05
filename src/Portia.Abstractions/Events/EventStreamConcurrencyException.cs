namespace Cntryl.Portia;

/// <summary>
///     Thrown by <see cref="IDomainEventWriter.AppendAsync" /> when a stream is not at the expected
///     physical position or another append session currently owns the stream. Raised-event saves use
///     the aggregate's committed event-stream position; audits use independent session streams.
///     The application decides when re-evaluation is safe. Opt in with <c>PortiaRetry.RunAsync</c>
///     from <c>Cntryl.Portia.DependencyInjection</c> to retry in fresh scopes.
/// </summary>
/// <param name="message">A description of the conflict.</param>
/// <param name="innerException">
///     The underlying store's own exception, if this was translated from one.
/// </param>
public sealed class EventStreamConcurrencyException(string message, Exception? innerException = null)
    : Exception(message, innerException);
