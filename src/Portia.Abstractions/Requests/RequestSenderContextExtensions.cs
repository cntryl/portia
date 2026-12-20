using System.Security.Claims;

namespace Cntryl.Portia;

/// <summary>Starts child work using explicit causal context and separately supplied transport credentials.</summary>
public static class RequestSenderContextExtensions
{
    /// <summary>Sends a remote child request and reports its transport outcome.</summary>
    /// <typeparam name="TRequest">The concrete request type.</typeparam>
    /// <param name="sender">The sender that dispatches the request.</param>
    /// <param name="request">The request to send.</param>
    /// <param name="parent">The execution that caused this request.</param>
    /// <param name="options">Optional route values. An explicit credential overrides the parent's validated credential.</param>
    /// <param name="ct">Cancels the caller's wait.</param>
    /// <returns>A completed handler result or the transport's evidence about an incomplete send.</returns>
    public static ValueTask<RemoteRequestOutcome> SendChildAsync<TRequest>(
        this IRemoteRequestSender sender,
        TRequest request,
        IExecutionContext parent,
        RemoteRequestOptions? options = null,
        CancellationToken ct = default
    ) where TRequest : IRequest =>
        sender.SendAsync(request, RemoteChildOptions(request, parent, options), ct);

    /// <summary>Sends a result-bearing remote child request and reports its transport outcome.</summary>
    /// <typeparam name="TRequest">The concrete request type.</typeparam>
    /// <typeparam name="TOut">The value returned when the request succeeds.</typeparam>
    /// <param name="sender">The sender that dispatches the request.</param>
    /// <param name="request">The request to send.</param>
    /// <param name="parent">The execution that caused this request.</param>
    /// <param name="options">Optional route values. An explicit credential overrides the parent's validated credential.</param>
    /// <param name="ct">Cancels the caller's wait.</param>
    /// <returns>A completed handler result or the transport's evidence about an incomplete send.</returns>
    public static ValueTask<RemoteRequestOutcome<TOut>> SendChildForResultAsync<TRequest, TOut>(
        this IRemoteRequestSender sender,
        TRequest request,
        IExecutionContext parent,
        RemoteRequestOptions? options = null,
        CancellationToken ct = default
    ) where TRequest : IRequest<TOut> =>
        sender.SendForResultAsync<TRequest, TOut>(request, RemoteChildOptions(request, parent, options), ct);

    /// <summary>Enqueues child work using the parent's correlation and causation identities.</summary>
    /// <typeparam name="TRequest">The concrete request type.</typeparam>
    /// <param name="sender">The publisher that accepts the request.</param>
    /// <param name="request">The request to enqueue.</param>
    /// <param name="parent">The execution that caused this request.</param>
    /// <param name="options">Optional routing and delivery controls. An explicit credential overrides the parent's validated credential.</param>
    /// <param name="ct">Cancels the publication.</param>
    /// <returns>Provider acceptance under its delivery and durability guarantees.</returns>
    public static ValueTask EnqueueChildAsync<TRequest>(
        this IRequestQueuePublisher sender,
        TRequest request,
        IExecutionContext parent,
        RequestQueueOptions? options = null,
        CancellationToken ct = default
    ) where TRequest : IRequest, IQueuable
    {
        if (options?.Metadata is not null)
            throw new ArgumentException("Use EnqueueAsync when supplying explicit request metadata.", nameof(options));

        var publication = options ?? new RequestQueueOptions();
        return sender.EnqueueAsync(request, publication with
        {
            Metadata = ChildMetadata(request, parent),
            ActorToken = Credential(publication.ActorToken, parent)
        }, ct);
    }

    /// <summary>Publishes a child notice using the parent's correlation and causation identities.</summary>
    /// <typeparam name="TRequest">The concrete request type.</typeparam>
    /// <param name="sender">The sender that broadcasts the request.</param>
    /// <param name="request">The request to publish.</param>
    /// <param name="parent">The execution that caused this request.</param>
    /// <param name="options">Optional routing. An explicit credential overrides the parent's validated credential.</param>
    /// <param name="ct">Cancels the publication.</param>
    /// <returns>Provider acceptance. Each subscriber dispatches independently.</returns>
    public static ValueTask PublishChildAsync<TRequest>(
        this INoticeRequestSender sender,
        TRequest request,
        IExecutionContext parent,
        RequestNoticeOptions? options = null,
        CancellationToken ct = default
    ) where TRequest : IRequest, INotifiable
    {
        if (options?.Metadata is not null)
            throw new ArgumentException("Use PublishAsync when supplying explicit request metadata.", nameof(options));

        var publication = options ?? new RequestNoticeOptions();
        return sender.PublishAsync(request, publication with
        {
            Metadata = ChildMetadata(request, parent),
            ActorToken = Credential(publication.ActorToken, parent)
        }, ct);
    }

    /// <summary>Creates a schedule template caused by the current execution.</summary>
    /// <typeparam name="TRequest">The concrete request type.</typeparam>
    /// <param name="sender">The scheduler that stores the template.</param>
    /// <param name="request">The request to schedule.</param>
    /// <param name="spec">When and how the request fires.</param>
    /// <param name="routeValues">
    ///     Values for any route segment the request's
    ///     <see cref="RequestRouteAttribute" /> left as <see cref="RequestRouteAttribute.Wildcard" />.
    /// </param>
    /// <param name="actor">
    ///     The explicit system identity under which every firing executes. User and
    ///     anonymous identities are rejected and no bearer credential is persisted.
    /// </param>
    /// <param name="parent">The execution this request inherits correlation and causation from.</param>
    /// <param name="ct">A token that can cancel the operation.</param>
    /// <returns>An identity that can later cancel the schedule.</returns>
    public static ValueTask<string> ScheduleAsync<TRequest>(
        this IRequestScheduler sender,
        TRequest request,
        RequestScheduleSpec spec,
        RequestRouteValues routeValues,
        ClaimsPrincipal actor,
        IExecutionContext parent,
        CancellationToken ct = default
    )
        where TRequest : IRequest, ISchedulable
        => sender.ScheduleAsync(request, spec, routeValues, actor, ChildMetadata(request, parent), ct);

    static RemoteRequestOptions RemoteChildOptions(
        IRequestBase request,
        IExecutionContext parent,
        RemoteRequestOptions? options
    )
    {
        if (options?.Metadata is not null)
            throw new ArgumentException("Use the direct send when supplying explicit request metadata.", nameof(options));

        return new RemoteRequestOptions
        {
            RouteValues = options?.RouteValues ?? RequestRouteValues.None,
            Metadata = ChildMetadata(request, parent),
            ActorToken = Credential(options?.ActorToken, parent)
        };
    }

    static string? Credential(string? supplied, IExecutionContext parent) =>
        supplied ?? RequestDispatchContext.GetTransportCredential(parent);

    static RequestMetadata ChildMetadata(IRequestBase request, IExecutionContext parent)
    {
        ArgumentNullException.ThrowIfNull(parent);
        return RequestMetadata.FromRequest(request, parent);
    }
}
