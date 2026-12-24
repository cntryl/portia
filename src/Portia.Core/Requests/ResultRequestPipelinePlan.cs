namespace Cntryl.Portia;

sealed class ResultRequestPipelinePlan<TOut>
{
    readonly (IRequestBehaviorInvocation<TOut> Invocation, Type Owner)[] _behaviors;
    readonly RequestGuardRegistration[] _guards;

    internal ResultRequestPipelinePlan(
        IEnumerable<RequestPipelineBehaviorRegistration> registrations,
        RequestGuardRegistration[] guards
    )
    {
        _behaviors = registrations.Reverse()
            .Where(registration => registration is IRequestBehaviorInvocation<TOut>)
            .Select(registration => ((IRequestBehaviorInvocation<TOut>)registration, registration.BehaviorType))
            .ToArray();
        _guards = guards;
    }

    internal bool IsEmpty => _behaviors.Length == 0 && _guards.Length == 0;

    internal ValueTask<Result<TOut>> InvokeAsync(
        IServiceProvider services,
        RequestHandlerRegistration registration,
        IRequest<TOut> request,
        IRequestContext context,
        CancellationToken ct
    )
    {
        if (_behaviors.Length == 0)
            return InvokeGuardedHandlerAsync(services, registration, request, context, ct);

        var frame = new RequestPipelineFrame<IRequest<TOut>>(this, services, registration, request, context,
            _behaviors.Length);
        var prior = PipelineContinuationContract.Current.Value;
        PipelineContinuationContract.Current.Value = frame;

        try
        {
            var pending = InvokeAtAsync(frame, 0, ct);

            if (pending.IsCompletedSuccessfully)
            {
                var result = pending.Result;
                frame.Complete();
                return ValueTask.FromResult(result);
            }


            return AwaitInvocationAsync(pending, frame, prior);
        }
        catch
        {
            frame.Complete();
            throw;
        }
        finally
        {
            PipelineContinuationContract.Current.Value = prior;
        }
    }

    static async ValueTask<Result<TOut>> AwaitInvocationAsync(
        ValueTask<Result<TOut>> pending,
        RequestPipelineFrame<IRequest<TOut>> frame,
        object? prior
    )
    {
        try
        {
            return await pending.ConfigureAwait(false);
        }
        finally
        {
            frame.Complete();
            PipelineContinuationContract.Current.Value = prior;
        }
    }

    RequestPipelineNext<TOut> CreateContinuation(RequestPipelineFrame<IRequest<TOut>> frame, int position) =>
        token => Continue(frame, position, token);

    ValueTask<Result<TOut>> Continue(RequestPipelineFrame<IRequest<TOut>> frame, int position, CancellationToken ct)
    {
        if (!ReferenceEquals(PipelineContinuationContract.Current.Value, frame))
            throw new InvalidOperationException(PipelineContinuationContract.SingleUseMessage);

        frame.Use(position);
        return InvokeAtAsync(frame, position + 1, ct);
    }

    ValueTask<Result<TOut>> InvokeAtAsync(
        RequestPipelineFrame<IRequest<TOut>> frame,
        int position,
        CancellationToken ct
    )
    {
        if (position == _behaviors.Length)
        {
            return _guards.Length == 0
                ? ValidateAsync(((IRequestInvocation<TOut>)frame.Registration)
                    .InvokeAsync(frame.Services, frame.Request, frame.Context, ct), frame.Registration.HandlerType,
                    "request handler")
                : InvokeGuardedHandlerAsync(frame.Services, frame.Registration, frame.Request, frame.Context, ct);
        }

        return InvokeBehaviorAsync(frame, position, ct);
    }

    async ValueTask<Result<TOut>> InvokeGuardedHandlerAsync(
        IServiceProvider services,
        RequestHandlerRegistration registration,
        IRequest<TOut> request,
        IRequestContext context,
        CancellationToken ct
    )
    {
        var guarded = await RequestCheckRunner.RunAsync(services, _guards, request, context, ct)
            .ConfigureAwait(false);

        if (!guarded.IsSuccess)
            return Result<TOut>.Failure(guarded.Error);

        return await ValidateAsync(((IRequestInvocation<TOut>)registration)
            .InvokeAsync(services, request, context, ct), registration.HandlerType,
            "request handler").ConfigureAwait(false);
    }

    ValueTask<Result<TOut>> InvokeBehaviorAsync(
        RequestPipelineFrame<IRequest<TOut>> frame,
        int position,
        CancellationToken ct
    )
    {
        var behavior = _behaviors[position];

        try
        {
            var pending = behavior.Invocation.InvokeAsync(frame.Services, frame.Request, frame.Context,
                CreateContinuation(frame, position), ct);

            if (pending.IsCompletedSuccessfully)
            {
                var result = pending.Result;
                RequestResults.Validate(result, behavior.Owner, "pipeline behavior");
                frame.Close(position);
                return ValueTask.FromResult(result);
            }


            return AwaitBehaviorAsync(pending, frame, position, behavior.Owner);
        }
        catch
        {
            frame.Close(position);
            throw;
        }
    }

    static async ValueTask<Result<TOut>> AwaitBehaviorAsync(
        ValueTask<Result<TOut>> pending,
        RequestPipelineFrame<IRequest<TOut>> frame,
        int position,
        Type owner
    )
    {
        try
        {
            var result = await pending.ConfigureAwait(false);
            RequestResults.Validate(result, owner, "pipeline behavior");
            return result;
        }
        finally
        {
            frame.Close(position);
        }
    }

    static ValueTask<Result<TOut>> ValidateAsync(ValueTask<Result<TOut>> pending, Type owner, string role)
    {
        if (!pending.IsCompletedSuccessfully)
            return AwaitValidationAsync(pending, owner, role);

        var result = pending.Result;
        RequestResults.Validate(result, owner, role);
        return ValueTask.FromResult(result);
    }

    static async ValueTask<Result<TOut>> AwaitValidationAsync(
        ValueTask<Result<TOut>> pending,
        Type owner,
        string role
    )
    {
        var result = await pending.ConfigureAwait(false);
        RequestResults.Validate(result, owner, role);
        return result;
    }
}
