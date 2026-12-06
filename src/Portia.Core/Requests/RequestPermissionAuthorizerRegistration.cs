using System.Diagnostics.CodeAnalysis;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Cntryl.Portia;

/// <summary>Resolves an application permission authorizer and shares its declarations with tooling.</summary>
/// <typeparam name="TRequest">The request.</typeparam>
/// <typeparam name="TAuthorizer">The application authorizer.</typeparam>
public sealed class RequestPermissionAuthorizerRegistration<TRequest,
    [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)]
TAuthorizer> : RequestAuthorizerRegistration
    where TRequest : IRequestBase
    where TAuthorizer : class, IRequestPermissionAuthorizer<TRequest>
{
    readonly RequestPermissionPolicy<TRequest> _policy;

    /// <summary>Captures the static permission declaration for both dispatch and export.</summary>
    /// <param name="stage">The application authorizer's pipeline stage.</param>
    public RequestPermissionAuthorizerRegistration(AuthorizationStage stage)
        : base(typeof(TRequest), typeof(TAuthorizer), stage)
    {
        _policy = TAuthorizer.Permissions
                  ?? throw new InvalidOperationException($"Authorizer '{typeof(TAuthorizer)}' must declare its permissions.");
    }

    internal override void Register(IServiceCollection services) => services.TryAddScoped<TAuthorizer>();

    internal override bool RequiresScopedPermissionEvaluator => true;

    internal override async ValueTask<Result> AuthorizeAsync(
        IServiceProvider services,
        IRequestBase request,
        IRequestContext context,
        CancellationToken ct
    )
    {
        var permissions = _policy.Select((TRequest)request);

        if (permissions is null)
        {
            return RequestError.Validation($"Unsupported value for the '{_policy.Selector}' authorization selector.");
        }

        var evaluator = services.GetRequiredService<IScopedPermissionEvaluator>();
        var authorizer = services.GetRequiredService<TAuthorizer>();
        var typedContext = (IRequestContext<TRequest>)context;
        Dictionary<string, string>? scopes = permissions.Count > 1 ? new(StringComparer.Ordinal) : null;

        foreach (var permission in permissions)
        {
            ct.ThrowIfCancellationRequested();

            if (scopes is null || !scopes.TryGetValue(permission.Scope, out var scopeId))
            {
                var resolved = await authorizer.ResolveScopeAsync(typedContext, permission.Scope, ct).ConfigureAwait(false);
                RequestResults.Validate(resolved, typeof(TAuthorizer), "permission scope resolver");

                if (!resolved.IsSuccess)
                    return resolved.Error;

                scopeId = resolved.Value;

                if (string.IsNullOrWhiteSpace(scopeId))
                {
                    throw new InvalidOperationException(
                        $"Authorizer '{typeof(TAuthorizer)}' resolved a blank identity for scope '{permission.Scope}'.");
                }

                scopes?.Add(permission.Scope, scopeId);
            }

            ct.ThrowIfCancellationRequested();
            var result = await evaluator.EvaluateAsync(context.Actor, permission, scopeId, ct).ConfigureAwait(false);
            RequestResults.Validate(result, evaluator.GetType(), "scoped permission evaluator");

            if (!result.IsSuccess)
                return result;
        }

        return Result.Success;
    }

    internal override JsonObject DescribePermissions()
    {
        if (_policy.Cases is not { } cases)
            return new JsonObject { ["permissions"] = Describe(_policy.Permissions) };

        var variants = new JsonObject();

        foreach (var (value, permissions) in cases)
            variants.Add(value, Describe(permissions));

        return new JsonObject { ["selector"] = _policy.Selector, ["cases"] = variants };
    }

    static JsonArray Describe(IReadOnlyList<RequestPermissionCheck> permissions)
    {
        var declarations = new JsonArray();

        foreach (var permission in permissions)
            declarations.Add((JsonNode)new JsonObject { ["name"] = permission.Name, ["scope"] = permission.Scope });

        return declarations;
    }
}
