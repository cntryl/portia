# The request pipeline

Every request needs a handler. Everything else is optional, and you add it only when the request
needs it:

| When | Add | It answers |
| --- | --- | --- |
| Always | A handler | What does this request do? |
| Access depends on what the actor may do | `[RequiresPermission("orders:read")]` | Does the actor hold this permission? |
| Access depends on the request's own data | An authorizer, `IRequestAuthorizer<T>` | May this actor attempt this request? |
| Other application state suggests it will fail | A guard, `IRequestGuard<T>` | Is it worth running the handler? |
| Something must wrap the handler | A pipeline behavior | What happens around the handler? |

A guard is a preflight, not an access check. Put "may this actor do this" in a permission or an
authorizer, and "does surrounding state allow this right now" in a guard.

## The order things run in

```text
dispatch
   │
   ▼
authorization ──── first denial ───────────────▶ failed Result
   1. Principal authorizers
   2. the declared permission, then Permission authorizers
   3. ResourceAccess authorizers
   4. StepUp authorizers
   │
   ▼
pipeline behaviors ── returns without continuing ▶ the behavior's own Result
   │
   ▼
guards ──────────── first failure ──────────────▶ failed Result
   │
   ▼
handler ─────────── aggregate rejects ──────────▶ failed Result
   │
   ▼
Result, back out through the behaviors
```

Three rules cover every stage:

- **Authorizers and guards run in the order you register them.** Portia checks the configured
  actor policy and the declared permission before application authorizers. Behaviors run by the
  `order` you give them, lowest outermost.
- **The first failure wins** and nothing after it runs.
- **Business validation reads are advisory.** An authorizer or guard may read stale state.
  The aggregate and its commit enforce local invariants. When work proceeds on a requirement
  spanning aggregates, choreography resolves it using the participants' committed acceptance or
  rejection.

Return a failure with the short form, which converts to `Result` and `Result<T>`:

```csharp
return RequestError.Forbidden("The actor may not open accounts.");
```

Pure formatting, normalization, reserved-value checks, and other synchronous domain policies stay
in application value objects and aggregates. Portia adds no guard DSL or domain-policy API.

## Dependency failures during unary dispatch

When a database provider throws `DbException` with `IsTransient` set, the request bus returns
transient `Unavailable`. HTTP maps that result to `503` and MCP returns a structured `Unavailable`
error. The sampled request span retains the original exception and callers receive a fixed message.
Caller cancellation still propagates as cancellation. Applications can return their own
`Unavailable` result when a provider-specific read failure or preflight check calls for it.

Each dispatch makes at most one handler attempt. The caller can retry with the original business
operation ID when the application supports exact retries. Keep unresolved writes explicit. An
`EventStreamCommitUnknownException` propagates through the bus even when its cause was transient,
and the caller reconciles the original operation. [Unknown commits](aggregates.md#resolve-append-conflicts-and-unknown-commits)

## What will surprise you

- **Behaviors never see an authorization denial.** Authorization runs outside the behavior chain, so
  a logging or metrics behavior does not observe denied requests. The
  `portia.authorization.duration` metric records them.
- **`context.Actor` is an immutable view shared by the request participants.** Read its identities,
  claims, issuers and roles directly. Use `ToClaimsPrincipal()` to give a claims API an independent
  mutable copy.
- **Nothing carries state from one stage to the next.** The context is read-only. When an authorizer
  and a handler need the same loaded data, inject one scoped service into both; they resolve from the
  same dependency-injection scope.

Handlers that need an issued identity for a business decision can call
`context.Actor.RequireIssuedIdentity(message)`. It returns the same subject and issuer used for
event attribution and gives the handler an expected forbidden result when the actor cannot be
attributed. Synchronous handlers can return `error.ToValueTask<T>()`. When the caller needs only
the outcome of a typed dispatch, `result.WithoutValue()` preserves its success or original error.

## One request, authorizer, guard, and handler

Accounts registers the command handler and the tenant and account authorizers in Core. An
account grant must match the account in the request. After authorizing the actor, Portia
checks participation through the same tenant directory used by workloads. This also applies
to trusted system execution and HTTP handoff authorization. An inactive tenant returns validation,
and an unconfirmed directory observation returns retryable unavailability. Workers check again
when they execute a queued request.
[Feature registration](../example/src/Acme.Accounts.Core/Features/Accounts/AccountsPortiaExtensions.cs) ·
[Account authorizer](../example/src/Acme.Accounts.Core/Features/Accounts/Authorization/AccountRequestAuthorizer.cs) ·
[Tenant participation](request-policy-design.md#one-tenant-directory-for-participation)

A failed authorizer prevents further dispatch. A failed guard prevents the handler from running.
The Accounts short-circuit test registers an aggregate executor that fails if called, then proves
that an unauthorized or out-of-scope request returns the expected error without reaching it.
[Admission test](../example/test/Acme.Accounts.Core.Tests/AccountFeatureTests.cs)

For an admitted request, the handler calls the aggregate executor with one decision and one commit
policy. The posting service applies the write pause to new transactions. When a posting already
committed, the transaction confirms the same terms on replay.
[Transaction posting](../example/src/Acme.Accounts.Core/Features/Transactions/Execution/TransactionPosting.cs) ·
[Transaction aggregate](../example/src/Acme.Accounts.Core/Features/Transactions/Aggregates/Transaction.cs)

## One guard reused across many requests

Request-family interfaces are application-owned capabilities. A single guard can target the
capability while unrelated request fields and result shapes remain concrete:

```csharp
using Cntryl.Portia;

public interface IClaimsTenantSlug : IRequestBase
{
    string TenantSlug { get; }
}

[Discriminator("tenants.create_tenant", 1)]
public sealed record CreateTenant(string TenantSlug) : IRequest, IClaimsTenantSlug;
[Discriminator("tenants.rename_tenant", 1)]
public sealed record RenameTenant(Uuid TenantId, string TenantSlug) : IRequest, IClaimsTenantSlug;
[Discriminator("tenants.preview_tenant_url", 1)]
public sealed record PreviewTenantUrl(string TenantSlug) : IRequest<string>, IClaimsTenantSlug;

public interface ITenantSlugDirectory
{
    ValueTask<bool> IsAvailableAsync(string slug, CancellationToken ct);
}

public sealed class AvailableTenantSlugGuard(ITenantSlugDirectory directory)
    : IRequestGuard<IClaimsTenantSlug>
{
    public async ValueTask<Result> GuardAsync(
        IRequestContext<IClaimsTenantSlug> context,
        CancellationToken ct) =>
        await directory.IsAvailableAsync(context.Request.TenantSlug, ct)
            ? Result.Success
            : RequestError.Conflict("That tenant slug appears to be occupied.");
}

// Features/Tenants/TenantsPortiaExtensions.cs
public static class TenantsPortiaExtensions
{
    public static PortiaBuilder AddTenantsFeature(this PortiaBuilder builder) =>
        builder.AddRequestGuard<AvailableTenantSlugGuard>();
}
```

Portia matches `IClaimsTenantSlug` by assignability, so the guard serves all three requests. New
requests opt in by implementing the interface; the guard does not enumerate concrete types.

## Soft rolling windows: "have you failed too many sign-ins?"

Rate limits, cooldowns, and lockout windows are the case guards fit best. They are time-bounded
questions answered from history, not invariants an aggregate can enforce, and a slightly stale
answer only ever lets one extra attempt through.

The aggregate records what happened. A failed sign-in changes no state, so it audits:

```csharp
using Cntryl.Portia;

[Discriminator("identity.sign_in_failed", 1)]
public sealed record SignInFailed(string Reason) : DomainEvent;

public sealed record AuthenticatedIdentity(Uuid UserId);

public sealed class UserIdentity : Aggregate
{
    public UserIdentity(Uuid id)
        : base(id, new EventStreamAddress("identity", "users", id.ToString()))
    {
    }

    public Result<AuthenticatedIdentity> Authenticate(string secret)
    {
        if (Verify(secret))
            return Result<AuthenticatedIdentity>.Success(new AuthenticatedIdentity(Id));
        AuditEvent(new SignInFailed("bad-secret"));
        return RequestError.Unauthorized("Those credentials did not match.");
    }

    bool Verify(string secret) => secret.Length > 0;
}
```

The handler commits either way, so the rejected attempt keeps its audit:

```csharp
[Discriminator("identity.sign_in", 1)]
public sealed record SignIn(Uuid UserId, string Secret) : IRequest<AuthenticatedIdentity>;

public sealed class SignInHandler(IAggregateExecutor aggregates)
    : IRequestHandler<SignIn, AuthenticatedIdentity>
{
    public ValueTask<Result<AuthenticatedIdentity>> HandleAsync(
        IRequestContext<SignIn> context,
        CancellationToken ct) =>
        aggregates.ExecuteAsync(
            new UserIdentity(context.Request.UserId),
            identity => AggregateOutcome.Commit(identity.Authenticate(context.Request.Secret)),
            context,
            ct);
}
```

A projection turns those audits into the window, and the guard reads it:

```csharp
public interface ISignInAttempts
{
    ValueTask<int> FailuresSinceAsync(Uuid userId, DateTimeOffset since, CancellationToken ct);
}

public sealed class SignInWindowGuard(ISignInAttempts attempts, TimeProvider time)
    : IRequestGuard<SignIn>
{
    public async ValueTask<Result> GuardAsync(
        IRequestContext<SignIn> context,
        CancellationToken ct) =>
        await attempts.FailuresSinceAsync(
            context.Request.UserId, time.GetUtcNow().AddMinutes(-15), ct) < 5
            ? Result.Success
            : RequestError.Forbidden("Too many recent sign-in attempts. Try again later.");
}
```

The guard runs before the handler, so a locked-out caller never reaches credential verification.
The count is eventually consistent, and that is the right trade here: the window is a soft policy,
not a hard invariant, so the aggregate stays free of attempt counters and the check costs one read.

Model it as aggregate state only when it becomes a real invariant — an account disabled until an
administrator re-enables it. That changes state, so the operation raises an event instead of
auditing, and the aggregate rejects the attempt authoritatively.

## String permissions resolved outside the JWT

The principal establishes actor identity. It need not carry the application's current permission
set. An authorizer can ask an application authorization store using actor, tenant, and a stable
string permission:

```csharp
using Cntryl.Portia;

[Discriminator("tenants.read_tenant_billing", 1)]
public sealed record ReadTenantBilling(Uuid TenantId) : IRequest<BillingView>;
public sealed record BillingView(string Plan);

public interface IApplicationAuthorizationStore
{
    ValueTask<bool> AllowsAsync(
        RequestActorView actor,
        Uuid tenantId,
        string permission,
        CancellationToken ct);
}

public sealed class ReadTenantBillingAuthorizer(IApplicationAuthorizationStore authorization)
    : IRequestAuthorizer<ReadTenantBilling>
{
    public async ValueTask<Result> AuthorizeAsync(
        IRequestContext<ReadTenantBilling> context,
        CancellationToken ct) =>
        await authorization.AllowsAsync(context.Actor, context.Request.TenantId,
            "tenant.billing.read", ct)
            ? Result.Success
            : RequestError.Forbidden("Billing access was denied.");
}

// Features/Billing/BillingPortiaExtensions.cs
public static class BillingPortiaExtensions
{
    public static PortiaBuilder AddBillingFeature(this PortiaBuilder builder) =>
        builder.AddRequestAuthorizer<ReadTenantBillingAuthorizer>();
}
```

Authentication still validates the credential at the ingress boundary. This authorizer uses the
resulting principal only as identity and obtains the permission decision from current application
state.

A handler can pass its execution context as the explicit parent of an outbound queue, notice, or
RPC request. Portia derives the child's correlation and cause from the parent. If the caller omits
a credential, Portia carries the opaque bearer credential established at ingress. An in-process
child retains that credential in its execution context. Actor claims and durable request metadata
carry identity and causation. The provider's receiving worker revalidates the credential and the
request pipeline applies the receiving request's actor policy. A request with the system actor
policy requires the validator to establish a system actor.

A durable schedule specifies a system identity in `RequestScheduleOptions`. Fitz stores the
authenticated system subject and issuer in the schedule definition. The scheduled actor validator
approves that identity when the schedule fires, and the resulting actor enters the ordinary request
pipeline. A scheduled child takes causal metadata from its parent and uses the explicit system
identity in its options.

## One permission authorizer for many request types

The permission itself can be part of an application-owned request-family contract. Declare it as
an explicit computed property: it is available through the interface inside the authorizer but is
not a public concrete-request member for input binding or serialization.

```csharp
using Cntryl.Portia;

public interface ITenantPermissionRequest : IRequestBase
{
    Uuid TenantId { get; }
    string RequiredPermission { get; }
}

public sealed record ReadBilling(Uuid TenantId)
    : IRequest<BillingSummary>, ITenantPermissionRequest
{
    string ITenantPermissionRequest.RequiredPermission => "tenant.billing.read";
}

public sealed record ChangeBillingPlan(Uuid TenantId, string Plan)
    : IRequest, ITenantPermissionRequest
{
    string ITenantPermissionRequest.RequiredPermission => "tenant.billing.write";
}

public sealed record ExportTenantMembers(Uuid TenantId)
    : IRequest<byte[]>, ITenantPermissionRequest
{
    string ITenantPermissionRequest.RequiredPermission => "tenant.members.export";
}

public sealed record BillingSummary(string Plan);

public interface ITenantAuthorizationStore
{
    ValueTask<bool> AllowsAsync(
        RequestActorView actor,
        Uuid tenantId,
        string permission,
        CancellationToken ct);
}

public sealed class TenantPermissionAuthorizer(ITenantAuthorizationStore authorization)
    : IRequestAuthorizer<ITenantPermissionRequest>
{
    public async ValueTask<Result> AuthorizeAsync(
        IRequestContext<ITenantPermissionRequest> context,
        CancellationToken ct) =>
        await authorization.AllowsAsync(context.Actor, context.Request.TenantId,
            context.Request.RequiredPermission, ct)
            ? Result.Success
            : RequestError.Forbidden("The required tenant permission was denied.");
}

// Features/Tenants/TenantsPortiaExtensions.cs
public static class TenantsPortiaExtensions
{
    public static PortiaBuilder AddTenantsFeature(this PortiaBuilder builder) =>
        builder.AddRequestAuthorizer<TenantPermissionAuthorizer>();
}
```

`RequiredPermission` cannot be supplied by a caller because it is not a public property of any
concrete record. Each request's code fixes its permission, while one authorizer owns lookup and
denial behavior.

## Advisory checks and authoritative outcomes

Cross-aggregate reads are permitted for proactive validation. A guard may query Inventory and reject
an order with obviously insufficient stock. Passing that check does not reserve stock or establish
a cross-aggregate invariant. The choreography must still ask Inventory to reserve it and handle
`InventoryReserved` or `InventoryReservationRejected` through explicit Order behavior.

Local validation is authoritative within the aggregate's atomic boundary. Advisory validation
improves the initial response. Outcome validation confirms the business requirement through the
owning participant's committed decision. Failure must lead to rejection, compensation, or an
explicit intervention state. See [validation authority](validation-authority.md).

## Guard versus authoritative invariant

A read model can reject obviously occupied slugs cheaply, but a successful read is only a hint. In
this example every slug has one authoritative aggregate stream; the aggregate verifies ownership,
and the repository save rejects an optimistic-concurrency race:

```csharp
using Cntryl.Portia;

public sealed record ClaimTenantSlug(Uuid SlugId, Uuid TenantId, string Slug) : IRequest;

public interface ITenantSlugRepository
{
    ValueTask<bool> AppearsOccupiedAsync(string slug, CancellationToken ct);
}

public sealed class TenantSlugReadGuard(ITenantSlugRepository slugs)
    : IRequestGuard<ClaimTenantSlug>
{
    public async ValueTask<Result> GuardAsync(
        IRequestContext<ClaimTenantSlug> context,
        CancellationToken ct) =>
        await slugs.AppearsOccupiedAsync(context.Request.Slug, ct)
            ? RequestError.Conflict("That slug appears to be occupied.")
            : Result.Success;
}

[Discriminator("tenants.slug_claimed", 1)]
public sealed record TenantSlugClaimed(Uuid TenantId, string Slug) : DomainEvent;

public sealed class TenantSlug : Aggregate
{
    public TenantSlug(Uuid slugId)
        : base(slugId, new EventStreamAddress("tenants", "slugs", slugId.ToString()))
    {
        On<TenantSlugClaimed>(ev => Owner = ev.TenantId);
    }

    public Uuid? Owner { get; private set; }

    public Result Claim(Uuid tenantId, string slug)
    {
        if (Owner is { } owner && owner != tenantId)
            return RequestError.Conflict("That slug is owned by another tenant.");
        if (Owner == tenantId)
            return Result.Success;

        RaiseEvent(new TenantSlugClaimed(tenantId, slug));
        return Result.Success;
    }
}

public sealed class ClaimTenantSlugHandler(IAggregateReader reader, IAggregateWriter writer)
    : IRequestHandler<ClaimTenantSlug>
{
    public async ValueTask<Result> HandleAsync(
        IRequestContext<ClaimTenantSlug> context,
        CancellationToken ct)
    {
        var request = context.Request;
        var ownership = await reader.HydrateAsync(new TenantSlug(request.SlugId), ct);
        var result = ownership.Claim(request.TenantId, request.Slug);
        if (!result.IsSuccess)
            return result;

        await writer.SaveAsync(ownership, context, ct);
        return result;
    }
}
```

Another request may claim the slug after `TenantSlugReadGuard` succeeds. That does not weaken the
decision: the later handler observes existing ownership, or its save loses the concurrency race and
throws `EventStreamConcurrencyException`. A guard is never a replacement for either check.

## Registration and execution

Authorization stages are a fixed vocabulary, so independent features order their policies without
agreeing on numbers:

| Stage | Runs | Use it for |
| --- | --- | --- |
| `Principal` | First | Facts about the actor alone, such as "the account is active" |
| `Permission` | Second | The declared `[RequiresPermission]`, then authorizers registered here |
| `ResourceAccess` | Third, the default | Access to the request's target |
| `StepUp` | Last | Elevated or recently confirmed authentication |

A complete composition keeps the stages visible:

```csharp
using Cntryl.Portia;
using Microsoft.Extensions.DependencyInjection;

public interface IApplicationCommand : IRequestBase;
public sealed record RunApplicationCommand : IRequest, IApplicationCommand;

public sealed class RunApplicationCommandHandler : IRequestHandler<RunApplicationCommand>
{
    public ValueTask<Result> HandleAsync(
        IRequestContext<RunApplicationCommand> context,
        CancellationToken ct) => ValueTask.FromResult(Result.Success);
}

public sealed class ApplicationAuthorizer : IRequestAuthorizer<IApplicationCommand>
{
    public ValueTask<Result> AuthorizeAsync(
        IRequestContext<IApplicationCommand> context,
        CancellationToken ct) => ValueTask.FromResult(Result.Success);
}

public sealed class ApplicationGuard : IRequestGuard<IApplicationCommand>
{
    public ValueTask<Result> GuardAsync(
        IRequestContext<IApplicationCommand> context,
        CancellationToken ct) => ValueTask.FromResult(Result.Success);
}

// Features/Application/ApplicationPortiaExtensions.cs
public static class ApplicationPortiaExtensions
{
    public static PortiaBuilder AddApplicationFeature(this PortiaBuilder builder) =>
        builder
            .AddRequestHandler<RunApplicationCommandHandler>()
            .AddRequestAuthorizer<ApplicationAuthorizer>()
            .AddRequestPipelineBehavior<ApplicationTransactionBehavior>(order: 0)
            .AddRequestGuard<ApplicationGuard>();
}

public sealed class ApplicationTransactionBehavior
    : IRequestPipelineBehavior<RunApplicationCommand>
{
    public async ValueTask<Result> HandleAsync(
        IRequestContext<RunApplicationCommand> context,
        RequestPipelineNext continuation,
        CancellationToken ct)
    {
        // Begin an application transaction here.
        var result = await continuation(ct);
        // Commit or roll back here.
        return result;
    }
}
```

A pipeline continuation belongs to one invocation and one behavior position. Call it at most once,
while that behavior remains active. Awaiting before the call is supported; retaining it for another
request, including nested or concurrent dispatch, is rejected with `InvalidOperationException`.
For streaming behaviors, the lifetime ends when enumeration completes or is disposed.

`AddRequestGuard<TGuard>()` is source-generated and reflection-free. The guard is registered as a
scoped service. For every command, result-bearing query, and streamed request, Portia selects every
guard whose scope is assignable from that request and runs them sequentially in registration order.
The first failure wins. A command receives that same `Result`; a query receives `Result<T>.Failure`
carrying the same `RequestError`; a stream ends before its first item with `RequestGuardException`
carrying that error, which HTTP streaming maps to a problem response. If every guard succeeds, Portia
returns the handler's result unchanged.

Cancellation and exceptions propagate. Returning `default(Result)` is a framework-boundary error
that names the offending guard. `AuthorizeAsync` does not run guards. An outer behavior that returns
without invoking its continuation also skips the guards, because neither the innermost preflight nor
the handler executes. One type cannot be registered as both a request authorizer and a request
guard; composition rejects it, because authorization and preflight run at different phases.

Each guard records `portia.guard.duration` with its component name and outcome.

Guards and authorizers read; they never change state. Take `IAggregateReader` to hydrate an
aggregate and `IDomainEventReader` to read events. Portia's practice analyzers report `PORTIA105`
for a guard, and `PORTIA106` for an authorizer, that takes one of Portia's write or dispatch APIs:
`IRequestBus`, a scheduler or queue publisher, `IAggregateWriter`, `IAggregateExecutor`, or an event or
projection store. Reading through an HTTP policy service or a read-model database is not reported.
If a repository also implements a projection-store contract, inject an application-facing query
interface that exposes only the read the guard or authorizer needs.

Every direct dispatch is a fresh attempt. Queue retry or redelivery creates a fresh dependency-
injection delivery scope, resolves scoped guards again, and reruns them; guard outcomes are never
cached across attempts.

## Require authorization by default

Authorization is opt-in per request by default. To make it fail closed, require it at the
composition root and name the requests — or request families — that are deliberately public:

```csharp
services.AddPortia()
    .RequireAuthorization(options => options
        .AllowAnonymous<PublicCatalogQuery>()
        .AllowAnonymous<IHealthRequest>());
```

Every registered request, including streamed requests, then needs an applicable
`IRequestAuthorizer<T>`, a `[RequiresPermission]`, or an anonymous allowance. Hosted startup lists
every unprotected request type in stable order before serving work, and dispatch refuses an
unprotected request with an exception that names the fix, so a missing allowance is never mistaken
for a real denial. Requests using the standard actor markers additionally require their principal policy.
See [Classifying request actors](application-setup.md#classifying-request-actors).

A request that acts within one tenant implements `ITenantRequest`, directly or through a request-family
interface, and the application selects `TenantRequestAuthorizer` once. Every such request is then
denied unless the actor's own tenant, resolved by the application's `IActorTenantResolver`, is the
tenant the request names; `ClaimTenantResolver` covers the common case of one tenant claim. A system
actor is exempt, so reactions and schedules act in any tenant. Hosted startup fails when the
authorizer is selected without a resolver.

```csharp
public interface IAccountRequest : ITenantRequest { Uuid AccountId { get; } }

[Discriminator("transactions.deposit_funds", 1)]
public sealed record DepositFunds(TenantId Tenant, Uuid AccountId, long AmountCents, Uuid RequestId)
    : IRequest, IAccountRequest;

// Features/Transactions/TransactionsPortiaExtensions.cs
public static class TransactionsPortiaExtensions
{
    public static PortiaBuilder AddTransactionsFeature(this PortiaBuilder builder)
    {
        builder.Services.AddSingleton<IActorTenantResolver>(new ClaimTenantResolver("tenant_id"));

        return builder.RequireAuthorization()
            .AddRequestHandler<DepositFundsHandler>()
            .AddRequestAuthorizer<TenantRequestAuthorizer>()
            .AddRequestAuthorizer<AccountRequestAuthorizer>();
    }
}
```

`TenantRequestAuthorizer` decides tenant membership only. Object-level access within the tenant,
such as whether the actor may touch this account, stays with the application's own authorizer.

## Testing application request policies

`ApplicationFixture` in `Cntryl.Portia.Testing` dispatches through the application's registered
bus in a fresh scope. Compose the feature with its application dependencies once per test and
assert what the caller receives.

```csharp
await using var app = new ApplicationFixture(ConfigureTenantFeature);

var result = await app.SendAsync(new CreateTenant("taken"), member, ct);

Assert.Equal(RequestErrorKind.Conflict, result.Error?.Kind);
```

Pass the actor explicitly for commands, queries, and streams. See the [testing guide](testing.md#requests)
for how to replace an application dependency while exercising the real request policy.
