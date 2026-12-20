namespace Cntryl.Portia;

/// <summary>Enqueues no-result requests for later dispatch through the request bus.</summary>
public interface IRequestQueuePublisher
{
    /// <summary>Publishes one queued request with optional routing, identity, and delivery controls.</summary>
    /// <typeparam name="TRequest">The concrete request type.</typeparam>
    /// <param name="request">The request to enqueue.</param>
    /// <param name="options">Optional publication controls. Providers must reject requested semantics they cannot honor.</param>
    /// <param name="ct">Cancels the publication.</param>
    /// <returns>Provider acceptance under its delivery and durability guarantees.</returns>
    ValueTask EnqueueAsync<TRequest>(
        TRequest request,
        RequestQueueOptions? options = null,
        CancellationToken ct = default
    ) where TRequest : IRequest, IQueuable;
}
