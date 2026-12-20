using System.Diagnostics.CodeAnalysis;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Cntryl.Portia;

/// <summary>Resolves an application permission authorizer and shares its declarations with tooling.</summary>
/// <typeparam name="TRequest">The request.</typeparam>
/// <typeparam name="TResolver">The application scope resolver.</typeparam>
sealed class RequestPermissionAuthorizerRegistration<TRequest,
    [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)]
TResolver> : RequestAuthorizerRegistration
    where TRequest : IRequestBase
    where TResolver : class, IRequestPermissionScopeResolver<TRequest>
{
    readonly RequestPermissionPolicy<TRequest> _policy;

    /// <summary>Captures the static permission declaration for both dispatch and export.</summary>
    internal RequestPermissionAuthorizerRegistration(RequestPermissionPolicy<TRequest> policy)
        : base(typeof(TRequest), typeof(TResolver))
    {
        _policy = policy ?? throw new ArgumentNullException(nameof(policy));
    }

    internal override void Register(IServiceCollection services) => services.TryAddScoped<TResolver>();

    internal override bool RequiresScopedPermissionEvaluator => true;

    internal override bool HasSameConfiguration(RequestAuthorizerRegistration other) =>
        other is RequestPermissionAuthorizerRegistration<TRequest, TResolver> scoped && ReferenceEquals(_policy, scoped._policy);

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

        var resolver = services.GetRequiredService<TResolver>();
        var typedContext = (IRequestContext<TRequest>)context;
        IScopedPermissionEvaluator? evaluator = null;
        var firstRecordCheck = permissions.Count;
        // Keep the first fixed scope inline and cache additional kinds only when another check can reuse them.
        RequestPermissionScope firstFixedScope = default;
        Dictionary<string, RequestPermissionScope>? additionalFixedScopes = null;

        for (var i = 0; i < permissions.Count; i++)
        {
            var permission = permissions[i];
            var scopeKind = permission.Scope;
            RequestPermissionScope scope;

            if (scopeKind is null)
            {
                if (firstRecordCheck == permissions.Count)
                    firstRecordCheck = i;

                continue;
            }

            if (scopeKind == firstFixedScope.Kind)
            {
                scope = firstFixedScope;
            }
            else if (additionalFixedScopes is null || !additionalFixedScopes.TryGetValue(scopeKind, out scope))
            {
                ct.ThrowIfCancellationRequested();
                var resolved = ValidateScope(
                    await resolver.ResolveScopeAsync(typedContext, scopeKind, ct).ConfigureAwait(false), scopeKind);

                if (!resolved.IsSuccess)
                    return resolved.Error;

                scope = resolved.Value;

                if (firstFixedScope.Kind is null)
                    firstFixedScope = scope;
                else if (i + 1 < permissions.Count)
                    (additionalFixedScopes ??= []).Add(scopeKind, scope);
            }

            ct.ThrowIfCancellationRequested();
            evaluator ??= services.GetRequiredService<IScopedPermissionEvaluator>();
            var result = await evaluator.EvaluateAsync(context.Actor.ToClaimsPrincipal(), permission.Name, scope, ct).ConfigureAwait(false);
            RequestResults.Validate(result, evaluator.GetType(), "scoped permission evaluator");

            if (!result.IsSuccess)
                return result;
        }

        if (firstRecordCheck == permissions.Count)
            return Result.Success;

        // Every fixed gate has passed. Resolve the record once and validate all of its kind constraints before evaluating grants.
        ct.ThrowIfCancellationRequested();
        var record = ValidateScope(await resolver.ResolveScopeAsync(typedContext, null, ct).ConfigureAwait(false), null);

        if (!record.IsSuccess)
            return record.Error;

        var recordScope = record.Value;

        for (var i = firstRecordCheck; i < permissions.Count; i++)
        {
            var permission = permissions[i];

            if (permission.Scope is null && !AllowsKind(permission.AllowedScopeKinds, recordScope.Kind))
                return ScopeKindForbidden();
        }

        evaluator ??= services.GetRequiredService<IScopedPermissionEvaluator>();

        for (var i = firstRecordCheck; i < permissions.Count; i++)
        {
            var permission = permissions[i];

            if (permission.Scope is not null)
                continue;

            ct.ThrowIfCancellationRequested();
            var result = await evaluator.EvaluateAsync(context.Actor.ToClaimsPrincipal(), permission.Name, recordScope, ct).ConfigureAwait(false);
            RequestResults.Validate(result, evaluator.GetType(), "scoped permission evaluator");

            if (!result.IsSuccess)
                return result;
        }

        return Result.Success;
    }

    static Result<RequestPermissionScope> ValidateScope(
        Result<RequestPermissionScope> resolved,
        string? scopeKind
    )
    {
        RequestResults.Validate(resolved, typeof(TResolver), "permission scope resolver");

        if (!resolved.IsSuccess)
            return resolved;

        var scope = resolved.Value;

        if (string.IsNullOrWhiteSpace(scope.Kind) || string.IsNullOrWhiteSpace(scope.Id))
            throw new InvalidOperationException($"Authorizer '{typeof(TResolver)}' resolved a blank scope kind or identity.");

        return scopeKind is null || scopeKind == scope.Kind ? resolved : ScopeKindForbidden();
    }

    static RequestError ScopeKindForbidden() =>
        RequestError.Forbidden("The resolved scope kind is outside the authorization policy.");

    static bool AllowsKind(IReadOnlyList<string> kinds, string resolvedKind)
    {
        for (var i = 0; i < kinds.Count; i++)
        {
            if (kinds[i] == resolvedKind)
                return true;
        }

        return false;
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
        {
            var declaration = new JsonObject { ["name"] = permission.Name };

            if (permission.Scope is { } scope)
            {
                declaration.Add("scope", scope);
            }
            else
            {
                var kinds = new JsonArray();

                foreach (var kind in permission.AllowedScopeKinds)
                    kinds.Add((JsonNode?)kind);

                declaration.Add("scopeFromRecord", true);
                declaration.Add("allowedScopeKinds", kinds);
            }

            declarations.Add((JsonNode)declaration);
        }

        return declarations;
    }
}
