namespace Cntryl.Portia;

sealed class UnaryRequestPipelinePlan
{
    readonly (IRequestBehaviorInvocation Invocation, Type Owner)[] _behaviors;
    readonly RequestGuardRegistration[] _guards;

    internal UnaryRequestPipelinePlan(
        IEnumerable<RequestPipelineBehaviorRegistration> registrations,
        RequestGuardRegistration[] guards
    )
    {
        _behaviors = registrations.Reverse()
            .Where(registration => registration is IRequestBehaviorInvocation)
            .Select(registration => ((IRequestBehaviorInvocation)registration, registration.BehaviorType)).ToArray();
        _guards = guards;
    }

    internal bool IsEmpty => _behaviors.Length == 0 && _guards.Length == 0;

    internal ValueTask<Result> InvokeAsync(
        IServiceProvider services,
        RequestHandlerRegistration registration,
        IRequest request,
        IRequestContext context,
        CancellationToken ct
    )
    {
        if (_behaviors.Length == 0)
            return InvokeGuardedHandlerAsync(services, registration, request, context, ct);

        var frame = new RequestPipelineFrame<IRequest>(this, services, registration, request, context,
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

    static async ValueTask<Result> AwaitInvocationAsync(
        ValueTask<Result> pending,
        RequestPipelineFrame<IRequest> frame,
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

    RequestPipelineNext CreateContinuation(RequestPipelineFrame<IRequest> frame, int position) =>
        token => Continue(frame, position, token);

    ValueTask<Result> Continue(RequestPipelineFrame<IRequest> frame, int position, CancellationToken ct)
    {
        if (!ReferenceEquals(PipelineContinuationContract.Current.Value, frame))
            throw new InvalidOperationException(PipelineContinuationContract.SingleUseMessage);

        frame.Use(position);
        return InvokeAtAsync(frame, position + 1, ct);
    }

    ValueTask<Result> InvokeAtAsync(RequestPipelineFrame<IRequest> frame, int position, CancellationToken ct)
    {
        if (position == _behaviors.Length)
        {
            return _guards.Length == 0
                ? ValidateAsync(((IRequestInvocation)frame.Registration)
                    .InvokeAsync(frame.Services, frame.Request, frame.Context, ct), frame.Registration.HandlerType,
                    "request handler")
                : InvokeGuardedHandlerAsync(frame.Services, frame.Registration, frame.Request, frame.Context, ct);
        }

        return InvokeBehaviorAsync(frame, position, ct);
    }

    async ValueTask<Result> InvokeGuardedHandlerAsync(
        IServiceProvider services,
        RequestHandlerRegistration registration,
        IRequest request,
        IRequestContext context,
        CancellationToken ct
    )
    {
        var guarded = await RequestCheckRunner.RunAsync(services, _guards, request, context, ct)
            .ConfigureAwait(false);

        if (!guarded.IsSuccess)
            return guarded;

        return await ValidateAsync(((IRequestInvocation)registration)
            .InvokeAsync(services, request, context, ct), registration.HandlerType,
            "request handler").ConfigureAwait(false);
    }

    ValueTask<Result> InvokeBehaviorAsync(
        RequestPipelineFrame<IRequest> frame,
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

    static async ValueTask<Result> AwaitBehaviorAsync(
        ValueTask<Result> pending,
        RequestPipelineFrame<IRequest> frame,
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

    static ValueTask<Result> ValidateAsync(ValueTask<Result> pending, Type owner, string role)
    {
        if (!pending.IsCompletedSuccessfully)
            return AwaitValidationAsync(pending, owner, role);

        var result = pending.Result;
        RequestResults.Validate(result, owner, role);
        return ValueTask.FromResult(result);
    }

    static async ValueTask<Result> AwaitValidationAsync(ValueTask<Result> pending, Type owner, string role)
    {
        var result = await pending.ConfigureAwait(false);
        RequestResults.Validate(result, owner, role);
        return result;
    }
}
