using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;

namespace Cntryl.Portia;

/// <summary>Describes an authorizer independently of its handler.</summary>
/// <param name="requestType">The request.</param>
/// <param name="authorizerType">The authorizer.</param>
public abstract class RequestAuthorizerRegistration(
    Type requestType,
    Type authorizerType) : IRequestCheck
{
    /// <summary>Gets the authorized request type.</summary>
    public Type RequestType { get; } = requestType;

    /// <summary>Gets the concrete authorizer.</summary>
    public Type AuthorizerType { get; } = authorizerType;

    /// <summary>Gets the request family this policy applies to.</summary>
    public Type ScopeType => RequestType;

    // The application's own authorizer type, not this generic registration wrapper — every
    // registration shares one wrapper type name, so reporting that would tag every authorization
    // measurement identically and name the wrong type in an uninitialized-result error.
    internal virtual string ComponentName { get; } = authorizerType.Name;

    internal virtual JsonObject? DescribePermissions() => null;
    internal virtual bool RequiresScopedPermissionEvaluator => false;
    internal virtual bool HasSameConfiguration(RequestAuthorizerRegistration other) => GetType() == other.GetType();

    internal virtual string StageName => "application";

    internal abstract ValueTask<Result> AuthorizeAsync(
        IServiceProvider services,
        IRequestBase request,
        IRequestContext context,
        CancellationToken ct
    );

    internal abstract void Register(IServiceCollection services);

    Type IRequestCheck.Owner => AuthorizerType;

    string IRequestCheck.Role => "request authorizer";

    ValueTask<Result> IRequestCheck.CheckAsync(
        IServiceProvider services,
        IRequestBase request,
        IRequestContext context,
        CancellationToken ct
    ) => AuthorizeAsync(services, request, context, ct);

    void IRequestCheck.Finished(long started, string outcome) =>
        PortiaTelemetry.AuthorizationFinished(started, ComponentName, StageName, outcome);
}
