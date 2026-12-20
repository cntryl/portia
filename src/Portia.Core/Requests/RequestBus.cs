using System.Data.Common;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Security.Claims;
using Microsoft.Extensions.DependencyInjection;

namespace Cntryl.Portia;

/// <summary>Dispatches through generated descriptors, resolving only the selected dependencies in the current scope.</summary>
/// <param name="services">The current application scope.</param>
/// <param name="registry">The composed generated registrations.</param>
public sealed class RequestBus(IServiceProvider services, RequestRegistry registry) : IRequestBus
{
    readonly PortiaContractMetadataRegistry? _contracts = services.GetService<PortiaContractMetadataRegistry>();

    /// <inheritdoc />
    public RequestDispatchContext CreateContext(ClaimsPrincipal actor, RequestMetadata? metadata = null)
        => new(actor, metadata: metadata, timeProvider: services.GetService<TimeProvider>());

    /// <inheritdoc />
    public async ValueTask<Result> AuthorizeAsync(
        IRequestBase request,
        RequestDispatchContext context,
        CancellationToken ct = default
    )
    {
        Validate(request, context, ct);
        var binding = context.BindRequest(request);

        if (!binding.IsSuccess)
            return Result.Failure(binding.Error);

        context = binding.Value;
        var registration = registry.Handler(request.GetType());
        var policies = registry.Policies(registration.RequestType);

        if (policies.IsUnprotected)
            ThrowUnprotectedRequest(registration.RequestType);

        var authorization = policies.HasAdmissionChecks
            ? await AuthorizeAsync(policies, request, registration.CreateContext(request, context), ct)
                .ConfigureAwait(false)
            : Result.Success;

        if (!authorization.IsSuccess)
            return authorization;

        var validation = ValidateContract(request, ct);
        return validation is null ? Result.Success : Result.Failure(validation);
    }

    /// <inheritdoc />
    public async ValueTask<Result> DispatchAsync(
        IRequest request,
        RequestDispatchContext context,
        CancellationToken ct = default
    )
    {
        Validate(request, context, ct);
        var binding = context.BindRequest(request);

        if (!binding.IsSuccess)
            return Result.Failure(binding.Error);

        context = binding.Value;
        var registration = registry.Handler(request.GetType());

        if (registration is not IRequestInvocation)
            ThrowNotHandledAs(registration, "IRequest");

        var policies = registry.Policies(registration.RequestType);
        var transport = context.Invocation.TransportName;
        using var activity = PortiaTelemetry.StartExecute(policies.Name, transport);
        var started = PortiaTelemetry.StartTimestamp();
        PortiaTelemetry.RequestStarted(policies.Name, transport);
        ObserveStarted(registration, context);
        var outcome = "fault";

        try
        {
            var result = await ExecuteAsync(registration, policies, request, context, ct).ConfigureAwait(false);
            PortiaTelemetry.RecordOutcome(activity, result.IsSuccess, result.Error);
            outcome = PortiaTelemetry.Outcome(result.IsSuccess, result.Error);
            return result;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            PortiaTelemetry.RecordCanceled(activity);
            outcome = "canceled";
            throw;
        }
        catch (EventStreamConcurrencyException)
        {
            var error = ConcurrencyError();
            PortiaTelemetry.RecordOutcome(activity, false, error);
            outcome = PortiaTelemetry.Outcome(false, error);
            throw;
        }
        catch (Exception ex) when (DependencyUnavailableError(ex) is { } error)
        {
            RecordUnavailable(activity, ex, error, ct, ref outcome);
            return Result.Failure(error);
        }
        catch (Exception ex)
        {
            PortiaTelemetry.RecordFault(activity, ex);
            throw;
        }
        finally
        {
            if (ProcessingObservation.IsEnabled)
            {
                ProcessingObservation.Record("request",
                    registration.RequestType.FullName ?? registration.RequestType.Name,
                    context.Metadata.RequestId.ToString(), context.ExecutionId.ToString(), outcome);
            }

            PortiaTelemetry.RequestFinished(started, policies.Name, transport, outcome);
        }
    }

    /// <inheritdoc />
    public async ValueTask<Result<TOut>> DispatchAsync<TOut>(
        IRequest<TOut> request,
        RequestDispatchContext context,
        CancellationToken ct = default
    )
    {
        Validate(request, context, ct);
        var binding = context.BindRequest(request);

        if (!binding.IsSuccess)
            return Result<TOut>.Failure(binding.Error);

        context = binding.Value;
        var registration = registry.Handler(request.GetType());

        if (registration is not IRequestInvocation<TOut>)
            ThrowNotHandledAs(registration, $"IRequest<{typeof(TOut)}>");

        var policies = registry.Policies(registration.RequestType);
        var transport = context.Invocation.TransportName;
        using var activity = PortiaTelemetry.StartExecute(policies.Name, transport);
        var started = PortiaTelemetry.StartTimestamp();
        PortiaTelemetry.RequestStarted(policies.Name, transport);
        ObserveStarted(registration, context);
        var outcome = "fault";

        try
        {
            var result = await ExecuteAsync(registration, policies, request, context, ct).ConfigureAwait(false);
            PortiaTelemetry.RecordOutcome(activity, result.IsSuccess, result.Error);
            outcome = PortiaTelemetry.Outcome(result.IsSuccess, result.Error);
            return result;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            PortiaTelemetry.RecordCanceled(activity);
            outcome = "canceled";
            throw;
        }
        catch (EventStreamConcurrencyException)
        {
            var error = ConcurrencyError();
            PortiaTelemetry.RecordOutcome(activity, false, error);
            outcome = PortiaTelemetry.Outcome(false, error);
            throw;
        }
        catch (Exception ex) when (DependencyUnavailableError(ex) is { } error)
        {
            RecordUnavailable(activity, ex, error, ct, ref outcome);
            return Result<TOut>.Failure(error);
        }
        catch (Exception ex)
        {
            PortiaTelemetry.RecordFault(activity, ex);
            throw;
        }
        finally
        {
            if (ProcessingObservation.IsEnabled)
            {
                ProcessingObservation.Record("request",
                    registration.RequestType.FullName ?? registration.RequestType.Name,
                    context.Metadata.RequestId.ToString(), context.ExecutionId.ToString(), outcome);
            }

            PortiaTelemetry.RequestFinished(started, policies.Name, transport, outcome);
        }
    }

    /// <inheritdoc />
    public IAsyncEnumerable<TOut> DispatchStreamAsync<TOut>(
        IStreamRequest<TOut> request,
        RequestDispatchContext context,
        CancellationToken ct = default
    )
    {
        // An iterator runs nothing until it is enumerated, so a missing argument is rejected here,
        // where the caller that passed it is still on the stack.
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        return EnumerateDispatchAsync(request, context, ct);
    }

    async IAsyncEnumerable<TOut> EnumerateDispatchAsync<TOut>(
        IStreamRequest<TOut> request,
        RequestDispatchContext context,
        [EnumeratorCancellation] CancellationToken ct
    )
    {
        ct.ThrowIfCancellationRequested();
        var binding = context.BindRequest(request);

        if (!binding.IsSuccess)
            throw new RequestGuardException(binding.Error);

        context = binding.Value;
        var registration = registry.Handler(request.GetType());

        if (registration is not IStreamRequestInvocation<TOut>)
            ThrowNotHandledAs(registration, $"IStreamRequest<{typeof(TOut)}>");

        var policies = registry.Policies(registration.RequestType);
        var requestContext = registration.CreateContext(request, context);
        var transport = context.Invocation.TransportName;
        using var activity = PortiaTelemetry.StartExecute(policies.Name, transport);
        var started = PortiaTelemetry.StartTimestamp();
        PortiaTelemetry.RequestStarted(policies.Name, transport);
        ObserveStarted(registration, context);
        var outcome = "fault";
        var completed = false;
        var observed = new StreamObservation();
        var suspended = false;

        try
        {
            var (authorization, validation) = await AuthorizeStreamAsync(registration, policies, request,
                requestContext,
                activity, observed, ct).ConfigureAwait(false);

            if (!authorization.IsSuccess)
            {
                PortiaTelemetry.RecordOutcome(activity, false, authorization.Error);
                outcome = PortiaTelemetry.Outcome(false, authorization.Error);
                // A denial is a settled outcome, not an incomplete enumeration: mark it settled
                // before throwing so the finally reports the denial rather than "fault".
                completed = true;
                throw new RequestAuthorizationException(authorization.Error);
            }


            if (validation is not null)
            {
                PortiaTelemetry.RecordOutcome(activity, false, validation);
                outcome = PortiaTelemetry.Outcome(false, validation);
                completed = true;
                throw new RequestGuardException(validation);
            }

            await foreach (var item in CatchStream(EnumerateStream(registration, policies, request, requestContext, ct),
                               activity, observed, policies.HasGuards, ct).ConfigureAwait(false))
            {
                // A consumer that stops early (break, FirstAsync, or its own exception) disposes this
                // iterator while it is suspended here, so the finally below runs with this still set.
                suspended = true;
                yield return item;
                suspended = false;
            }

            outcome = "success";
            PortiaTelemetry.RecordOutcome(activity, true, null);
            completed = true;
        }
        finally
        {
            // A failed guard or commit-time concurrency race is a settled request outcome, not a fault.
            if (!completed && observed.Failure is { } streamError)
            {
                outcome = PortiaTelemetry.Outcome(false, streamError);
                completed = true;
            }

            if (!completed && observed.Faulted)
            {
                outcome = "fault";
                completed = true;
            }

            // Stopping early cancels the remaining work unless disposal observed a different failure.
            if (!completed && (observed.Canceled || suspended))
            {
                PortiaTelemetry.RecordCanceled(activity);
                outcome = "canceled";
                completed = true;
            }

            if (!completed)
                PortiaTelemetry.RecordFault(activity);


            if (ProcessingObservation.IsEnabled)
            {
                ProcessingObservation.Record("request",
                    registration.RequestType.FullName ?? registration.RequestType.Name,
                    context.Metadata.RequestId.ToString(), context.ExecutionId.ToString(), outcome);
            }

            PortiaTelemetry.RequestFinished(started, policies.Name, transport, outcome);
        }
    }

    // Preflight runs outside an iterator catch so its exception is recorded before the iterator settles.
    async ValueTask<(Result Authorization, RequestError? Validation)> AuthorizeStreamAsync(
        RequestHandlerRegistration registration,
        RequestPolicies policies,
        IRequestBase request,
        IRequestContext requestContext,
        Activity? activity,
        StreamObservation observed,
        CancellationToken ct
    )
    {
        try
        {
            if (policies.IsUnprotected)
                ThrowUnprotectedRequest(registration.RequestType);

            var authorization = await AuthorizeAsync(policies, request, requestContext, ct).ConfigureAwait(false);
            return (authorization, authorization.IsSuccess ? ValidateContract(request, ct) : null);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            observed.Canceled = true;
            PortiaTelemetry.RecordCanceled(activity);
            throw;
        }
        catch (EventStreamConcurrencyException)
        {
            observed.Failure = ConcurrencyError();
            PortiaTelemetry.RecordOutcome(activity, false, observed.Failure);
            throw;
        }
        catch (Exception ex)
        {
            observed.Faulted = true;
            observed.Canceled = false;
            PortiaTelemetry.RecordFault(activity, ex);
            throw;
        }
    }

    RequestError? ValidateContract(IRequestBase request, CancellationToken ct) =>
        PortiaContractValidation.Validate(_contracts, request, ct);

    internal static RequestError ConcurrencyError() => new(RequestErrorKind.Conflict,
        "The request conflicted with a concurrent update.", true);

    // A yield return cannot sit inside a try with a catch, so enumeration is wrapped in methods
    // that can, keeping mid-stream faults on the activity like the unary paths.
    static async IAsyncEnumerable<TOut> CatchStream<TOut>(
        IAsyncEnumerable<TOut> source,
        Activity? activity,
        StreamObservation observed,
        bool hasGuards,
        [EnumeratorCancellation] CancellationToken ct
    )
    {
        var enumerator = source.GetAsyncEnumerator(ct);

        try
        {
            while (true)
            {
                var (hasValue, value) = await MoveNextAsync(enumerator, activity, observed, hasGuards, ct)
                    .ConfigureAwait(false);

                if (!hasValue)
                {
                    yield break;
                }
                else
                {
                    yield return value!;
                }
            }
        }
        finally
        {
            await DisposeAsync(enumerator, activity, observed, ct).ConfigureAwait(false);
        }
    }

    static async ValueTask<(bool HasValue, TOut? Value)> MoveNextAsync<TOut>(
        IAsyncEnumerator<TOut> enumerator,
        Activity? activity,
        StreamObservation observed,
        bool hasGuards,
        CancellationToken ct
    )
    {
        try
        {
            return await enumerator.MoveNextAsync().ConfigureAwait(false)
                ? (true, enumerator.Current)
                : (false, default);
        }
        catch (RequestGuardException ex) when (hasGuards)
        {
            observed.Failure = ex.Error;
            PortiaTelemetry.RecordOutcome(activity, false, ex.Error);
            throw;
        }
        catch (EventStreamConcurrencyException)
        {
            var error = ConcurrencyError();
            observed.Failure = error;
            PortiaTelemetry.RecordOutcome(activity, false, error);
            throw;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            observed.Canceled = true;
            PortiaTelemetry.RecordCanceled(activity);
            throw;
        }
        catch (Exception ex)
        {
            observed.Faulted = true;
            observed.Canceled = false;
            PortiaTelemetry.RecordFault(activity, ex);
            throw;
        }
    }

    static async ValueTask DisposeAsync<TOut>(
        IAsyncEnumerator<TOut> enumerator,
        Activity? activity,
        StreamObservation observed,
        CancellationToken ct
    )
    {
        try
        {
            await enumerator.DisposeAsync().ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            observed.Failure = null;
            observed.Faulted = false;
            observed.Canceled = true;
            PortiaTelemetry.RecordCanceled(activity);
            throw;
        }
        catch (EventStreamConcurrencyException)
        {
            var error = ConcurrencyError();
            observed.Failure = error;
            PortiaTelemetry.RecordOutcome(activity, false, error);
            throw;
        }
        catch (Exception ex)
        {
            observed.Failure = null;
            observed.Faulted = true;
            observed.Canceled = false;
            PortiaTelemetry.RecordFault(activity, ex);
            throw;
        }
    }

    // What the enumeration wrappers observed on behalf of the dispatch iterator, which cannot catch.
    sealed class StreamObservation
    {
        // A failed guard or commit-time concurrency race: a settled outcome that still propagates.
        public RequestError? Failure { get; set; }

        // An unexpected failure, including one raised while an early stop disposes the stream.
        public bool Faulted { get; set; }

        public bool Canceled { get; set; }
    }

    // Behaviors are selected by scope assignability, which says nothing about request shape: a
    // request can implement a no-result family interface and IRequest<TOut> at once, so a
    // behavior registered against that family reaches this dispatch without being able to serve
    // it. Skipping a shape it cannot serve is the same answer scope matching already gives.
    ValueTask<Result> ExecuteAsync(
        RequestHandlerRegistration registration,
        RequestPolicies policies,
        IRequest request,
        RequestDispatchContext dispatchContext,
        CancellationToken ct
    )
    {
        if (policies.IsUnprotected)
            ThrowUnprotectedRequest(registration.RequestType);

        if (!policies.HasAdmissionChecks && ValidateContract(request, ct) is { } invalid)
            return ValueTask.FromResult(Result.Failure(invalid));

        if (!policies.HasAdmissionChecks && policies.Unary.IsEmpty)
            return InvokeHandlerAsync(registration, request, dispatchContext, ct);


        if (!policies.HasAdmissionChecks)
        {
            return InvokeAsync(registration, policies, request, registration.CreateContext(request, dispatchContext),
                ct);
        }

        return AuthorizeAndInvokeAsync(registration, policies, request, dispatchContext, ct);
    }

    async ValueTask<Result> AuthorizeAndInvokeAsync(
        RequestHandlerRegistration registration,
        RequestPolicies policies,
        IRequest request,
        RequestDispatchContext dispatchContext,
        CancellationToken ct
    )
    {
        var requestContext = registration.CreateContext(request, dispatchContext);
        var authorization = await AuthorizeAsync(policies, request, requestContext, ct)
            .ConfigureAwait(false);

        if (!authorization.IsSuccess)
            return authorization;

        var validation = ValidateContract(request, ct);
        return validation is null
            ? await InvokeAsync(registration, policies, request, requestContext, ct).ConfigureAwait(false)
            : Result.Failure(validation);
    }

    ValueTask<Result<TOut>> ExecuteAsync<TOut>(
        RequestHandlerRegistration registration,
        RequestPolicies policies,
        IRequest<TOut> request,
        RequestDispatchContext dispatchContext,
        CancellationToken ct
    )
    {
        if (policies.IsUnprotected)
            ThrowUnprotectedRequest(registration.RequestType);

        if (!policies.HasAdmissionChecks && ValidateContract(request, ct) is { } invalid)
            return ValueTask.FromResult(Result<TOut>.Failure(invalid));

        if (!policies.HasAdmissionChecks && policies.Result<TOut>().IsEmpty)
            return InvokeHandlerAsync(registration, request, dispatchContext, ct);

        if (!policies.HasAdmissionChecks)
        {
            return InvokeAsync(registration, policies, request, registration.CreateContext(request, dispatchContext),
                ct);
        }

        return AuthorizeAndInvokeAsync(registration, policies, request, dispatchContext, ct);
    }

    async ValueTask<Result<TOut>> AuthorizeAndInvokeAsync<TOut>(
        RequestHandlerRegistration registration,
        RequestPolicies policies,
        IRequest<TOut> request,
        RequestDispatchContext dispatchContext,
        CancellationToken ct
    )
    {
        var requestContext = registration.CreateContext(request, dispatchContext);
        var authorization = await AuthorizeAsync(policies, request, requestContext, ct)
            .ConfigureAwait(false);

        if (!authorization.IsSuccess)
            return Result<TOut>.Failure(authorization.Error);

        var validation = ValidateContract(request, ct);
        return validation is null
            ? await InvokeAsync(registration, policies, request, requestContext, ct).ConfigureAwait(false)
            : Result<TOut>.Failure(validation);
    }

    ValueTask<Result> InvokeAsync(
        RequestHandlerRegistration registration,
        RequestPolicies policies,
        IRequest request,
        IRequestContext context,
        CancellationToken ct
    )
    {
        if (policies.Unary.IsEmpty)
            return InvokeHandlerAsync(registration, request, context, ct);

        return policies.Unary.InvokeAsync(services, registration, request, context, ct);
    }

    async ValueTask<Result> InvokeHandlerAsync(
        RequestHandlerRegistration registration,
        IRequest request,
        IRequestContext context,
        CancellationToken ct
    )
    {
        var result = await ((IRequestInvocation)registration).InvokeAsync(services, request, context, ct)
            .ConfigureAwait(false);
        RequestResults.Validate(result, registration.HandlerType, "request handler");
        return result;
    }

    async ValueTask<Result> InvokeHandlerAsync(
        RequestHandlerRegistration registration,
        IRequest request,
        RequestDispatchContext context,
        CancellationToken ct
    )
    {
        var result = await ((IRequestInvocation)registration).InvokeUnsharedAsync(services, request, context, ct)
            .ConfigureAwait(false);
        RequestResults.Validate(result, registration.HandlerType, "request handler");
        return result;
    }

    ValueTask<Result<TOut>> InvokeAsync<TOut>(
        RequestHandlerRegistration registration,
        RequestPolicies policies,
        IRequest<TOut> request,
        IRequestContext context,
        CancellationToken ct
    )
    {
        var plan = policies.Result<TOut>();

        if (plan.IsEmpty)
            return InvokeHandlerAsync(registration, request, context, ct);

        return plan.InvokeAsync(services, registration, request, context, ct);
    }

    async ValueTask<Result<TOut>> InvokeHandlerAsync<TOut>(
        RequestHandlerRegistration registration,
        IRequest<TOut> request,
        IRequestContext context,
        CancellationToken ct
    )
    {
        var result = await ((IRequestInvocation<TOut>)registration).InvokeAsync(services, request, context, ct)
            .ConfigureAwait(false);
        RequestResults.Validate(result, registration.HandlerType, "request handler");
        return result;
    }

    async ValueTask<Result<TOut>> InvokeHandlerAsync<TOut>(
        RequestHandlerRegistration registration,
        IRequest<TOut> request,
        RequestDispatchContext context,
        CancellationToken ct
    )
    {
        var result = await ((IRequestInvocation<TOut>)registration)
            .InvokeUnsharedAsync(services, request, context, ct).ConfigureAwait(false);
        RequestResults.Validate(result, registration.HandlerType, "request handler");
        return result;
    }

    IAsyncEnumerable<TOut> EnumerateStream<TOut>(
        RequestHandlerRegistration registration,
        RequestPolicies policies,
        IStreamRequest<TOut> request,
        IRequestContext context,
        CancellationToken ct
    ) =>
        policies.Stream<TOut>().Invoke(services, registration, request, context, ct);

    ValueTask<Result> AuthorizeAsync(
        RequestPolicies policies,
        IRequestBase request,
        IRequestContext context,
        CancellationToken ct
    )
    {
        if (policies.ActorPolicy is { } policy && ActorPolicyError(policy, context.Actor) is { } denial)
            return ValueTask.FromResult(Result.Failure(denial));

        return request is ITenantRequest tenant
            ? AuthorizeTenantAsync(policies, tenant, context, ct)
            : RequestCheckRunner.RunAsync(services, policies.Authorizers, request, context, ct);
    }

    async ValueTask<Result> AuthorizeTenantAsync(
        RequestPolicies policies,
        ITenantRequest request,
        IRequestContext context,
        CancellationToken ct
    )
    {
        var authorization = await RequestCheckRunner.RunAsync(services, policies.Authorizers, request, context, ct)
            .ConfigureAwait(false);

        return authorization.IsSuccess
            ? await TenantParticipationAdmission.CheckAsync(services.GetService<ITenantDirectory>(), request.Tenant, ct)
                .ConfigureAwait(false)
            : authorization;
    }

    static RequestError? ActorPolicyError(RequestActorPolicy policy, RequestActorView actor)
    {
        if (policy == RequestActorPolicy.Public)
            return null;

        if (!ActorAttribution.TryFromAuthenticatedActor(actor, out _))
        {
            return RequestError.Unauthorized(policy == RequestActorPolicy.System
                ? "The request requires one unambiguous authenticated system actor."
                : "The request requires one unambiguous authenticated actor.");
        }

        return policy == RequestActorPolicy.System && !RequestActor.IsSystem(actor)
            ? RequestError.Forbidden("The request requires a system actor.")
            : null;
    }

    // An unprotected request under RequireAuthorization() is a composition mistake, not an access
    // decision: throwing names the fix, where a Forbidden result would pass for a real denial.
    [DoesNotReturn]
    void ThrowUnprotectedRequest(Type requestType)
    {
        if (registry.ConflictingActorPolicyTypes.Contains(requestType))
            throw new InvalidOperationException($"Request type '{requestType.FullName}' has conflicting actor policy declarations.");

        if (registry.InvalidActorClassificationTypes.Contains(requestType))
        {
            throw new InvalidOperationException(
                $"Request type '{requestType.FullName}' must implement exactly one actor marker: IAuthenticatedRequest, ISystemRequest, or IPublicRequest.");
        }

        if (registry.MissingActorAuthorizationTypes.Contains(requestType))
        {
            if (typeof(IPublicRequest).IsAssignableFrom(requestType))
            {
                throw new InvalidOperationException(
                    $"Public request type '{requestType.FullName}' requires AllowAnonymous<IPublicRequest>() or a narrower public request family allowance.");
            }

            var family = typeof(ISystemRequest).IsAssignableFrom(requestType)
                ? nameof(ISystemRequest)
                : nameof(IAuthenticatedRequest);
            throw new InvalidOperationException(
                $"Request type '{requestType.FullName}' requires a Principal-stage authorizer bound to {family} or a narrower actor-family interface.");
        }


        throw new InvalidOperationException(
            $"Request type '{requestType.FullName}' has no applicable request authorizer or [RequiresPermission], and RequireAuthorization() is enabled. Register an authorizer, declare a permission, or call RequireAuthorization(options => options.AllowAnonymous<{requestType.Name}>()).");
    }

    // A request type can implement more than one request contract, but one registration serves it.
    // Dispatching through a contract it is not handled as is a composition mistake, named here
    // rather than surfacing as a cast failure inside the pipeline. Callers test the shape themselves
    // so the contract name is only rendered on the failure path, never per dispatch.
    [DoesNotReturn]
    static void ThrowNotHandledAs(RequestHandlerRegistration registration, string dispatchedAs) =>
        throw new InvalidOperationException(
            $"Request type '{registration.RequestType.FullName}' is handled as {registration.Shape}, so it cannot be dispatched as {dispatchedAs}.");

    internal static RequestError? DependencyUnavailableError(Exception exception) => exception switch
    {
        NewerEventSchemaVersionException =>
            RequestError.Unavailable("This host cannot read the event schema required for this request."),
        DbException { IsTransient: true } when !FatalFailure.Contains(exception) =>
            RequestError.Unavailable("A database dependency is temporarily unavailable."),
        _ => null
    };

    static void RecordUnavailable(
        Activity? activity,
        Exception exception,
        RequestError error,
        CancellationToken ct,
        ref string outcome
    )
    {
        if (ct.IsCancellationRequested)
        {
            PortiaTelemetry.RecordCanceled(activity);
            outcome = "canceled";
            ct.ThrowIfCancellationRequested();
        }

        if (activity is { IsAllDataRequested: true })
            _ = activity.AddException(exception);

        PortiaTelemetry.RecordOutcome(activity, false, error);
        outcome = PortiaTelemetry.Outcome(false, error);
    }

    static void ObserveStarted(RequestHandlerRegistration registration, RequestDispatchContext context)
    {
        if (!ProcessingObservation.IsEnabled)
            return;

        var name = registration.RequestType.FullName ?? registration.RequestType.Name;
        var execution = context.ExecutionId.ToString();
        ProcessingObservation.Record("request", name, context.Metadata.RequestId.ToString(), execution, "started");
        ProcessingObservation.Record("correlation", name, context.CorrelationId.ToString(), execution, "inherited");
        ProcessingObservation.Record("causation", name, context.CausationId?.ToString(), execution, "inherited");
    }

    // The context's constructor already rejected a null actor, so there is nothing left to check
    // about it here.
    static void Validate(IRequestBase request, RequestDispatchContext context, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        ct.ThrowIfCancellationRequested();
    }
}
