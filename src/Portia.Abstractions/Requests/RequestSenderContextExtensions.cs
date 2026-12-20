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

    /// <summary>Creates a schedule template caused by the parent execution.</summary>
    /// <typeparam name="TRequest">The concrete request type.</typeparam>
    /// <param name="sender">The scheduler that stores the template.</param>
    /// <param name="request">The request to schedule.</param>
    /// <param name="parent">The execution that caused this request.</param>
    /// <param name="options">The definition, explicit system identity, and optional routing.</param>
    /// <param name="ct">Cancels the operation.</param>
    /// <returns>The concrete route, which can later cancel or replace the schedule.</returns>
    public static ValueTask<string> ScheduleChildAsync<TRequest>(
        this IRequestScheduler sender,
        TRequest request,
        IExecutionContext parent,
        RequestScheduleOptions options,
        CancellationToken ct = default
    ) where TRequest : IRequest, ISchedulable
    {
        ArgumentNullException.ThrowIfNull(options);

        if (options.Metadata is not null)
            throw new ArgumentException("Use ScheduleAsync when supplying explicit request metadata.", nameof(options));

        return sender.ScheduleAsync(request, options with { Metadata = ChildMetadata(request, parent) }, ct);
    }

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
