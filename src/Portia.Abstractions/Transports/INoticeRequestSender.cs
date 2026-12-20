namespace Cntryl.Portia;

/// <summary>
///     Publishes a no-result request over live fanout. A request published without a subscriber is lost.
/// </summary>
public interface INoticeRequestSender
{
    /// <summary>Publishes a request marked <see cref="INotifiable" />.</summary>
    /// <typeparam name="TRequest">The concrete request type.</typeparam>
    /// <param name="request">The request to publish.</param>
    /// <param name="options">Optional route values, credential, and logical metadata.</param>
    /// <param name="ct">Cancels the publication.</param>
    /// <returns>Provider acceptance. Each subscriber dispatches independently.</returns>
    ValueTask PublishAsync<TRequest>(
        TRequest request,
        RequestNoticeOptions? options = null,
        CancellationToken ct = default
    ) where TRequest : IRequest, INotifiable;
}
