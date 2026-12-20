using System.Collections.Concurrent;
using System.Security.Claims;
using Microsoft.Extensions.DependencyInjection;

namespace Cntryl.Portia.Testing;

/// <summary>Captures one-way publications and schedule definitions, and dispatches RPC through the test application's request bus.</summary>
/// <param name="scopes">Supplies an independent receiver scope for each remote request.</param>
/// <param name="registrations">The application's generated transport registrations.</param>
/// <remarks>Publications are observations for assertions. This provider does not run delivery workers or a schedule clock.</remarks>
public sealed class InMemoryRequestTransports(
    IServiceScopeFactory scopes,
    IEnumerable<RequestTransportRegistration> registrations)
    : IRequestQueuePublisher, INoticeRequestSender, IRemoteRequestSender, IRequestScheduler
{
    readonly RequestTransportCatalog _catalog = new(registrations);
    readonly ConcurrentQueue<TestRequestPublication> _queued = new();
    readonly ConcurrentQueue<TestRequestPublication> _notices = new();
    readonly ConcurrentDictionary<string, TestRequestSchedule> _schedules = new(StringComparer.Ordinal);

    /// <summary>Gets a snapshot of accepted queue publications and their delivery options.</summary>
    public IReadOnlyList<TestRequestPublication> Queued => _queued.ToArray();

    /// <summary>Gets a snapshot of published notices.</summary>
    public IReadOnlyList<TestRequestPublication> Notices => _notices.ToArray();

    /// <summary>Gets a snapshot of current schedule definitions by cancellation identity.</summary>
    public IReadOnlyDictionary<string, TestRequestSchedule> Schedules => new Dictionary<string, TestRequestSchedule>(_schedules);

    /// <inheritdoc />
    public ValueTask EnqueueAsync<TRequest>(
        TRequest request,
        RequestQueueOptions? options = null,
        CancellationToken ct = default
    ) where TRequest : IRequest
    {
        ArgumentNullException.ThrowIfNull(request);
        options?.Validate();
        _ = _catalog.Require(request.GetType(), RequestTransportId.Queue);
        var delivery = options is { Delay: not null } or { TtlHours: not null }
            ? new RequestQueueOptions(options.Delay, options.TtlHours)
            : null;
        return Capture(_queued, request, options?.RouteValues ?? RequestRouteValues.None, options?.ActorToken,
            options?.Metadata ?? RequestMetadata.FromRequest(request), delivery, ct);
    }

    /// <inheritdoc />
    public ValueTask PublishAsync<TRequest>(
        TRequest request,
        RequestNoticeOptions? options = null,
        CancellationToken ct = default
    ) where TRequest : IRequest
    {
        ArgumentNullException.ThrowIfNull(request);
        _ = _catalog.Require(request.GetType(), RequestTransportId.Notice);
        return Capture(_notices, request, options?.RouteValues ?? RequestRouteValues.None, options?.ActorToken,
            options?.Metadata ?? RequestMetadata.FromRequest(request), null, ct);
    }

    /// <inheritdoc />
    public async ValueTask<RemoteRequestOutcome> SendAsync<TRequest>(
        TRequest request,
        RemoteRequestOptions? options = null,
        CancellationToken ct = default
    ) where TRequest : IRequest
    {
        if (ct.IsCancellationRequested)
            return new RemoteRequestOutcome.NotDispatched();

        _ = Route(request, options?.RouteValues ?? RequestRouteValues.None, "rpc");
        var metadata = options?.Metadata ?? RequestMetadata.FromRequest(request);
        metadata.Validate(request);
        await using var scope = scopes.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var dispatched = false;

        try
        {
            var actor = await ActorAsync(services, options?.ActorToken, ct).ConfigureAwait(false);

            if (!actor.IsSuccess)
                return new RemoteRequestOutcome.Completed(Result.Failure(actor.Error));

            if (ct.IsCancellationRequested)
                return new RemoteRequestOutcome.NotDispatched();

            var bus = services.GetRequiredService<IRequestBus>();
            var context = bus.CreateContext(actor.Value, metadata).WithValidatedTransportCredential(options?.ActorToken);
            dispatched = true;
            var result = await bus.DispatchAsync(request, context, ct).ConfigureAwait(false);
            return new RemoteRequestOutcome.Completed(result);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return dispatched ? new RemoteRequestOutcome.OutcomeUnknown() : new RemoteRequestOutcome.NotDispatched();
        }
    }

    /// <inheritdoc />
    public async ValueTask<RemoteRequestOutcome<TOut>> SendForResultAsync<TRequest, TOut>(
        TRequest request,
        RemoteRequestOptions? options = null,
        CancellationToken ct = default
    ) where TRequest : IRequest<TOut>
    {
        if (ct.IsCancellationRequested)
            return new RemoteRequestOutcome<TOut>.NotDispatched();

        _ = Route(request, options?.RouteValues ?? RequestRouteValues.None, "rpc");
        var metadata = options?.Metadata ?? RequestMetadata.FromRequest(request);
        metadata.Validate(request);
        await using var scope = scopes.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var dispatched = false;

        try
        {
            var actor = await ActorAsync(services, options?.ActorToken, ct).ConfigureAwait(false);

            if (!actor.IsSuccess)
                return new RemoteRequestOutcome<TOut>.Completed(Result<TOut>.Failure(actor.Error));

            if (ct.IsCancellationRequested)
                return new RemoteRequestOutcome<TOut>.NotDispatched();

            var bus = services.GetRequiredService<IRequestBus>();
            var context = bus.CreateContext(actor.Value, metadata).WithValidatedTransportCredential(options?.ActorToken);
            dispatched = true;
            var result = await bus.DispatchAsync(request, context, ct).ConfigureAwait(false);
            return new RemoteRequestOutcome<TOut>.Completed(result);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return dispatched ? new RemoteRequestOutcome<TOut>.OutcomeUnknown() : new RemoteRequestOutcome<TOut>.NotDispatched();
        }
    }

    /// <inheritdoc />
    public ValueTask<string> EnsureAsync<TRequest>(
        TRequest request,
        RequestScheduleOptions options,
        CancellationToken ct = default
    ) where TRequest : IRequest =>
        SaveSchedule(request, options, stable: true, ct);

    /// <inheritdoc />
    public ValueTask<string> ScheduleAsync<TRequest>(
        TRequest request,
        RequestScheduleOptions options,
        CancellationToken ct = default
    ) where TRequest : IRequest =>
        SaveSchedule(request, options, stable: false, ct);

    /// <inheritdoc />
    public ValueTask CancelAsync(string scheduleId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(scheduleId);
        ct.ThrowIfCancellationRequested();
        _ = _schedules.TryRemove(scheduleId, out _);
        return ValueTask.CompletedTask;
    }

    static ValueTask Capture(
        ConcurrentQueue<TestRequestPublication> publications,
        IRequest request,
        RequestRouteValues routeValues,
        string? actorToken,
        RequestMetadata metadata,
        RequestQueueOptions? options,
        CancellationToken ct
    )
    {
        ArgumentNullException.ThrowIfNull(routeValues);
        ArgumentNullException.ThrowIfNull(metadata);
        metadata.Validate(request);
        ct.ThrowIfCancellationRequested();
        publications.Enqueue(new TestRequestPublication(request, routeValues, actorToken, metadata, options));
        return ValueTask.CompletedTask;
    }

    ValueTask<string> SaveSchedule(IRequest request, RequestScheduleOptions options, bool stable, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(options);
        var spec = options.Spec;
        spec.ValidateQueueHandoff();

        if (spec.EnqueueOnFiring)
            RequestScheduleSpec.RequireHandoffTransports(request, _catalog.Get(request.GetType()));

        var route = Route(request, options.RouteValues, "schedule");
        var metadata = options.ResolveMetadata(request, route, stable);
        metadata.Validate(request);
        ct.ThrowIfCancellationRequested();

        if (!options.TryGetSystemIdentity(out var identity))
            throw new ArgumentException("Schedules require one explicit system actor with an issued subject.", nameof(options));

        _schedules[route] = new TestRequestSchedule(request, spec, RequestActor.CreateSystem(identity.Subject, identity.Issuer), metadata);
        return ValueTask.FromResult(route);
    }

    string Route(IRequestBase request, RequestRouteValues values, string transport)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(values);
        var capability = transport == "rpc" ? RequestTransportId.Callable : RequestTransportId.Schedule;
        var template = _catalog.Require(request.GetType(), capability).Route;

        var realm = values.Realm;

        if (request is ITenantRequest tenant)
        {
            var tenantRealm = tenant.Tenant.Value
                ?? throw new InvalidOperationException("A tenant request requires a tenant to resolve its route.");

            if (realm is not null && !string.Equals(realm, tenantRealm, StringComparison.Ordinal))
                throw new InvalidOperationException("The supplied route realm does not match the request's tenant.");

            realm = tenantRealm;
        }

        return $"{transport}://{TransportSegment(template.Realm, realm)}/{TransportSegment(template.Area, values.Area)}/{TransportSegment(template.Resource, values.Resource)}/{TransportSegment(template.Operation, values.Operation)}";
    }

    static string TransportSegment(string declared, string? supplied)
    {
        if (declared != RequestRouteAttribute.Wildcard && supplied is not null &&
            !string.Equals(declared, supplied, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("The supplied route segment does not match its declaration.");
        }

        return Segment(declared, supplied);
    }

    static string Segment(string template, string? value) => template == RequestRouteAttribute.Wildcard
        ? value is { Length: > 0 } ? value : throw new ArgumentException("A wildcard route segment requires a concrete value.", nameof(value))
        : template;

    static ValueTask<Result<ClaimsPrincipal>> ActorAsync(IServiceProvider services, string? token, CancellationToken ct) =>
        services.GetService<IRequestActorValidator>() is { } validator
            ? validator.ValidateAsync(token, ct)
            : ValueTask.FromResult(token is null
                ? Result<ClaimsPrincipal>.Success(RequestActor.Anonymous)
                : Result<ClaimsPrincipal>.Failure(RequestError.Unauthorized("A test actor validator is required for bearer tokens.")));
}

/// <summary>Captures a typed one-way publication for assertions about application intent.</summary>
/// <param name="Request">The published request.</param>
/// <param name="RouteValues">The supplied wildcard substitutions.</param>
/// <param name="ActorToken">The supplied test credential.</param>
/// <param name="Metadata">The logical request identity.</param>
/// <param name="QueueOptions">Optional queue delay and lifetime.</param>
public sealed record TestRequestPublication(
    IRequest Request,
    RequestRouteValues RouteValues,
    string? ActorToken,
    RequestMetadata Metadata,
    RequestQueueOptions? QueueOptions)
{
    /// <inheritdoc />
    public override string ToString() => Request.GetType().Name;
}

/// <summary>Captures a scheduled definition independently of the delivery of its firing.</summary>
/// <param name="Request">The request template.</param>
/// <param name="Spec">The timing and delivery intent.</param>
/// <param name="Actor">The system actor that owns the definition.</param>
/// <param name="Metadata">The logical request identity.</param>
public sealed record TestRequestSchedule(IRequest Request, RequestScheduleSpec Spec, ClaimsPrincipal Actor, RequestMetadata Metadata);
