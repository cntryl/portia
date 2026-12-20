namespace Cntryl.Portia;

/// <summary>Sends a request to an out-of-process handler through the ordinary request pipeline.</summary>
public interface IRemoteRequestSender
{
    /// <summary>Sends a request without a result payload and reports its transport outcome.</summary>
    /// <typeparam name="TRequest">The concrete request type.</typeparam>
    /// <param name="request">The request to send.</param>
    /// <param name="options">Optional route values, credential, and request metadata.</param>
    /// <param name="ct">Cancels the caller's wait.</param>
    /// <returns>A completed handler result or the transport's evidence about an incomplete send.</returns>
    ValueTask<RemoteRequestOutcome> SendAsync<TRequest>(
        TRequest request,
        RemoteRequestOptions? options = null,
        CancellationToken ct = default
    ) where TRequest : IRequest, ICallable;

    /// <summary>Sends a result-bearing request and reports its transport outcome.</summary>
    /// <typeparam name="TRequest">The concrete request type.</typeparam>
    /// <typeparam name="TOut">The value returned when the request succeeds.</typeparam>
    /// <param name="request">The request to send.</param>
    /// <param name="options">Optional route values, credential, and request metadata.</param>
    /// <param name="ct">Cancels the caller's wait.</param>
    /// <returns>A completed handler result or the transport's evidence about an incomplete send.</returns>
    ValueTask<RemoteRequestOutcome<TOut>> SendForResultAsync<TRequest, TOut>(
        TRequest request,
        RemoteRequestOptions? options = null,
        CancellationToken ct = default
    ) where TRequest : IRequest<TOut>, ICallable;
}
