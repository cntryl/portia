---
name: portia-request-authorization
description: Design or review request actor, tenant, resource, permission, guard, and entry-point authorization in a Portia application. Use when classifying actors, adding authorizers or guards, protecting retries, or exposing HTTP, MCP, queue, or schedule entry points.
license: Apache-2.0
---

# Authorize Portia requests

Trace the principal, tenant, target resource, and public entry point before the handler.
Authorization decides whether the actor may attempt the request. Guards decide whether
surrounding application state makes it worth running. Aggregates remain authoritative for
business invariants.

Use the [command-design skill](../portia-command-design/SKILL.md) for write intent and
[query-design skill](../portia-query-design/SKILL.md) for read access and absence. Use
[test-authoring skill](../portia-test-authoring/SKILL.md) for denial and retry evidence.

## Completion criteria

The access design is complete when actor identity, tenant and resource scope, authorization stage,
guard scope, transport authentication, allowed entry points, retry checks, and denial behavior are
explicit. Application authorization must not be inferred from transport authentication.

## Classify the actor

Every request must declare exactly one actor marker when `RequireRequestActors()` or
`RequireAuthorization()` is enabled:

| Marker | Use for |
| --- | --- |
| `IAuthenticatedRequest` | An attributable principal with exactly one unambiguous authenticated identity. |
| `ISystemRequest` | An attributable Portia system principal for internal or scheduled operations. |
| `IPublicRequest` | Intentional anonymous or signed-in public access. Apply permission, signed-link, or resource checks separately. |

Do not infer actor identity from the request payload. System actors need a stable attributable
identity. Public does not mean unguarded; it means the actor marker permits public entry subject
to applicable authorizers and transport policy.

`RequireRequestActors()` reports actor classification. `RequireAuthorization()` fail-closes
dispatch and requires each request to have an authorizer, permission, or narrow anonymous
allowance. Do not add an unconditional allowance merely to satisfy startup validation.

## Choose the access check

| Question | Component |
| --- | --- |
| Is the actor of the required type or subject? | Actor marker plus built-in actor authorizer. |
| Does the actor hold a global or named permission? | `[RequiresPermission]` or `IRequestPermissionAuthorizer<TRequest>`. |
| May this actor access this tenant/resource/request data? | `IRequestAuthorizer<TRequest>` using the authenticated or system actor. |
| Is surrounding state currently applicable? | `IRequestGuard<TRequest>` with read-only preflight. |
| Does the aggregate allow the business transition? | Its handler and atomic stream; never an authorizer or guard. |

Authorization runs before pipeline behaviors, guards, and handlers. Authorizers and guards run
in registration order. The first failure stops dispatch. A guard is advisory for mutable state
and must not be the authoritative consistency boundary.

Use a family interface for a capability shared across several concrete requests. Register the
guard or authorizer once and make each request opt into it. Keep resource-specific request data
in concrete authorizers.

```csharp
public sealed record CancelShipment(Uuid ShipmentId, Uuid CancellationId)
    : IRequest, IIdentifiedRequest, IAuthenticatedRequest;

public sealed class CancelShipmentAuthorizer(IShipmentGrant grants)
    : IRequestAuthorizer<CancelShipment>
{
    public ValueTask<Result> AuthorizeAsync(
        IRequestContext<CancelShipment> context,
        CancellationToken ct) =>
        grants.MayCancelAsync(context.Actor, context.Request.ShipmentId, ct);
}
```

## Compose fail-closed behavior

Enable actor classification and default authorization at the application composition root:

```csharp
builder.RequireRequestActors()
    .RequireAuthorization(options => options
        .AllowAnonymous<PublicStatus>());
```

Register the application authorizer and guards in the owning feature. Explicitly allow only
public requests that must bypass actor authentication. Keep transport authentication separate
from resource authorization.

Do not pass authorization decisions through mutable `IRequestContext.Actor` copies. Read the
actor once or resolve application-owned grants from scoped dependencies. Authorizers, guards,
and handlers are separate stages; no stage state is carried implicitly to the next.

## Protect retries and entry points

Authorize retries under the same actor, tenant, resource, and operation rules as the first
attempt. A replay that matches a committed operation may return its recorded outcome only after
authorization succeeds. Never return a recorded outcome to an unauthorized replay.

Expose only intended entry points. For HTTP and MCP, bind authentication and authorization
policies at the adapter while dispatching the same request through `IRequestBus`. Mark queries
with `IReadOnlyRequest`; GET or MCP read-only hints do not replace authorization.
Require authorization on hosted admin endpoints and tool/resource mappings.

## Good example

`GetAccount` is authenticated and targets a tenant and account. The account authorizer checks
the actor's account grant before protected read ports run. A tenant guard then rejects requests
outside served tenants. The denied request never reaches the handler or projection repository.
The exact retry of an authorized write follows the same pipeline and may confirm the original
committed outcome, but never a conflicting actor or resource.

## Bad examples

- A handler checks whether `Request.UserId` equals a claimed actor. The payload can be forged
  or omit transport identity. Use the authenticated execution actor and an authorizer.
- A guard loads an account balance and refuses a shortfall. That is a mutable business invariant;
  keep local invariants in the aggregate and the cross-owner requirement in authoritative
  choreography.
- A public request uses an authenticated marker solely to pass startup validation. Classify the
  intent accurately and add only the permissions or signed-link checks that public access requires.
- A direct HTTP or MCP handler bypasses `IRequestBus`. It skips registered authorizers and guards.

## Evidence to produce

- Dispatch allowed, denied, cross-tenant, cross-resource, and public requests through the real
  pipeline. Assert first denial stops handlers, guards, and protected reads.
- Exercise authorization before and after the guard. Assert authorization failures reveal no
  recorded outcome and guard failures skip the handler.
- Repeat a committed write under the same and conflicting actor, tenant, resource, and operation
  identity. Assert conflicting or unauthorized retries cannot confirm another principal's result.
- Test hosted HTTP, MCP, queue, or schedule exposure with actor policy, missing identity,
  revocation, and direct-entry bypass cases.
