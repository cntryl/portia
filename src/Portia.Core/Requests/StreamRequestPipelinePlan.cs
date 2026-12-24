using System.Runtime.CompilerServices;

namespace Cntryl.Portia;

sealed class StreamRequestPipelinePlan<TOut>
{
    readonly IStreamRequestBehaviorInvocation<TOut>[] _behaviors;
    readonly RequestGuardRegistration[] _guards;

    internal StreamRequestPipelinePlan(
        IEnumerable<RequestPipelineBehaviorRegistration> registrations,
        RequestGuardRegistration[] guards
    )
    {
        _guards = guards;
        _behaviors = registrations.OfType<IStreamRequestBehaviorInvocation<TOut>>().Reverse().ToArray();
    }

    internal IAsyncEnumerable<TOut> Invoke(
        IServiceProvider services,
        RequestHandlerRegistration registration,
        IStreamRequest<TOut> request,
        IRequestContext context,
        CancellationToken ct
    ) =>
        new FrameBoundEnumerable(this,
            new RequestPipelineFrame<IStreamRequest<TOut>>(this, services, registration, request, context,
                _behaviors.Length), ct);

    StreamRequestPipelineNext<TOut>
        CreateContinuation(RequestPipelineFrame<IStreamRequest<TOut>> frame, int position) =>
        token => Continue(frame, position, token);

    ContinuationStream Continue(
        RequestPipelineFrame<IStreamRequest<TOut>> frame,
        int position,
        CancellationToken ct
    )
    {
        if (!ReferenceEquals(PipelineContinuationContract.Current.Value, frame))
            throw new InvalidOperationException(PipelineContinuationContract.SingleUseMessage);

        frame.Use(position);
        return new ContinuationStream(frame, position, InvokeAt(frame, position + 1, ct));
    }

    IAsyncEnumerable<TOut> InvokeAt(
        RequestPipelineFrame<IStreamRequest<TOut>> frame,
        int position,
        CancellationToken ct
    ) =>
        position == _behaviors.Length
            ? _guards.Length == 0
                ? ((IStreamRequestInvocation<TOut>)frame.Registration)
                .Invoke(frame.Services, frame.Request, frame.Context, ct)
                : EnumerateGuardedHandler(frame, ct)
            : EnumerateBehavior(frame, position, ct);

    // Guards sit innermost, exactly as for unary requests: behaviors wrap them, and a failure ends
    // the stream before the handler runs or any item is produced.
    async IAsyncEnumerable<TOut> EnumerateGuardedHandler(
        RequestPipelineFrame<IStreamRequest<TOut>> frame,
        [EnumeratorCancellation] CancellationToken ct
    )
    {
        var guarded = await RequestCheckRunner.RunAsync(frame.Services, _guards, frame.Request, frame.Context, ct)
            .ConfigureAwait(false);

        if (!guarded.IsSuccess)
            throw new RequestGuardException(guarded.Error);

        await foreach (var item in ((IStreamRequestInvocation<TOut>)frame.Registration)
                       .Invoke(frame.Services, frame.Request, frame.Context, ct).WithCancellation(ct)
                       .ConfigureAwait(false))
        {
            yield return item;
        }
    }

    async IAsyncEnumerable<TOut> EnumerateBehavior(
        RequestPipelineFrame<IStreamRequest<TOut>> frame,
        int position,
        [EnumeratorCancellation] CancellationToken ct
    )
    {
        try
        {
            await foreach (var item in _behaviors[position]
                               .Invoke(frame.Services, frame.Request, frame.Context,
                                   CreateContinuation(frame, position), ct)
                               .WithCancellation(ct).ConfigureAwait(false))
            {
                yield return item;
            }
        }
        finally
        {
            frame.Close(position);
        }
    }

    async IAsyncEnumerable<TOut> Enumerate(
        RequestPipelineFrame<IStreamRequest<TOut>> frame,
        [EnumeratorCancellation] CancellationToken ct
    )
    {
        try
        {
            await foreach (var item in InvokeAt(frame, 0, ct).WithCancellation(ct)
                               .ConfigureAwait(false))
            {
                yield return item;
            }
        }
        finally
        {
            frame.Complete();
        }
    }

    // A cold iterator can otherwise run the handler again without invoking the delegate twice.
    sealed class ContinuationStream(
        RequestPipelineFrame<IStreamRequest<TOut>> frame,
        int position,
        IAsyncEnumerable<TOut> source) : IAsyncEnumerable<TOut>
    {
        int _started;

        public IAsyncEnumerator<TOut> GetAsyncEnumerator(CancellationToken cancellationToken = default)
        {
            frame.EnsureActive(position);

            if (Interlocked.Exchange(ref _started, 1) != 0)
                throw new InvalidOperationException(PipelineContinuationContract.SingleUseMessage);

            return new ContinuationEnumerator(frame, position, source.GetAsyncEnumerator(cancellationToken));
        }
    }

    sealed class ContinuationEnumerator(
        RequestPipelineFrame<IStreamRequest<TOut>> frame,
        int position,
        IAsyncEnumerator<TOut> inner) : IAsyncEnumerator<TOut>
    {
        public TOut Current => inner.Current;

        public ValueTask<bool> MoveNextAsync()
        {
            frame.EnsureActive(position);
            return inner.MoveNextAsync();
        }

        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }

    sealed class FrameBoundEnumerable(
        StreamRequestPipelinePlan<TOut> plan,
        RequestPipelineFrame<IStreamRequest<TOut>> frame,
        CancellationToken dispatchToken) : IAsyncEnumerable<TOut>
    {
        public IAsyncEnumerator<TOut> GetAsyncEnumerator(CancellationToken cancellationToken = default) =>
            new FrameBoundEnumerator(frame,
                plan.Enumerate(frame, dispatchToken).GetAsyncEnumerator(cancellationToken));
    }

    sealed class FrameBoundEnumerator(
        RequestPipelineFrame<IStreamRequest<TOut>> frame,
        IAsyncEnumerator<TOut> inner) : IAsyncEnumerator<TOut>
    {
        public TOut Current => inner.Current;

        public ValueTask<bool> MoveNextAsync() => InvokeWithFrame(static iterator => iterator.MoveNextAsync());

        public ValueTask DisposeAsync() => InvokeWithFrame(static iterator => iterator.DisposeAsync());

        TValue InvokeWithFrame<TValue>(Func<IAsyncEnumerator<TOut>, TValue> action)
        {
            var prior = PipelineContinuationContract.Current.Value;
            PipelineContinuationContract.Current.Value = frame;

            try
            {
                return action(inner);
            }
            finally
            {
                PipelineContinuationContract.Current.Value = prior;
            }
        }
    }
}
