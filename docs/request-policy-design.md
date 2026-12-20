# Request contracts, access and tenant participation

One request declaration describes its input, result shape, stable wire name and version when
serialized, and the business information other components use. The application separately
selects where the request can enter and who can dispatch it. Changing one transport or host's
exposure does not change the request's contract or grant dispatch access.

## Request contracts and exposure

Keep `IRequest`, `IRequest<T>`, and `IStreamRequest<T>` for the three shapes. Retain
`IReadOnlyRequest`, `IIdentifiedRequest`, and `ITenantRequest` where their meaning is used.
These describe business intent, a replay identity, or a target tenant. They grant no privileges.
Ordinary request declarations use the concrete shape interfaces. Retain the shared
`IRequestBase` constraint for reusable request families, authorizers, and guards. It does not
provide a dispatch overload for a request with an unknown shape.

Move `ICallable` and `IQueuable` to explicit exposure registration at the ingress or route
composition. Each route binds one request contract and validates its serializability and shape
before publishing the route. In-process requests run through the same authorization policy.
Worker routes use the current delivery contracts and keep their sender, actor validation, and
terminal handling semantics. Schedule-to-queue and the later RPC migration follow
[the transport decision](design-decisions.md#portia-wraps-fitz-when-it-adds-a-framework-guarantee).

Replace `IAuthenticatedRequest`, `IPublicRequest`, and `ISystemRequest` with one actor policy
on the registered request or family. Incompatible declarations fail startup. An explicit public
policy is required for anonymous dispatch. A system-only policy accepts only Portia's trusted
execution path after the transport validates the sender and actor kind. Typed APIs and
generated dispatch remove application casts to `IUnaryRequest`. Queue-specific terminal
handler registration stays with its transport. It already has the route and delivery context.

| Accounts request | Current declaration and registration | Target |
| --- | --- | --- |
| `GetAccount` | Typed unary, read-only, tenant-bound account request, callable marker, discriminator, plus endpoint and authorization composition. | The contract keeps its shape, read-only intent, account and tenant inputs, and wire name. HTTP and MCP register their exposure. The host selects the actor and account-grant policies. |
| `WithdrawFunds` | Unary with a tenant, account and replay ID. Accounts composes its handler, HTTP exposure, and authorization. | Keep the identified tenant command and the current authorization rules. Adding a queue route is a composition choice that requires its own authenticated ingress. |
| An internal receipt command | The request uses a system marker and an authorizer checks the system actor. | The handler registration selects system-only dispatch. A reactor can dispatch it with trusted context. Remote transport exposure requires a separate declaration and actor validation. |

This changes application composition, route declarations, and system and public marker types in
**000.026**. Retaining markers while adding optional route metadata would leave two ways to
assign exposure or actor kind. The migration should produce compile or startup errors for
missing or ambiguous policy, list changes in the changelog, and migrate Accounts and smoke
consumers in the same series. During rollout, qualify both route declaration and handler
policy together. A new route with a missing policy, a marker and policy that disagree, or an
old sender that supplies no required actor proof must fail closed. Enabling the route must
never implicitly supply public policy.

During migration, `AddRequestActorPolicy<TRequest>` selects the policy in application composition.
An explicit declaration may also target a shared request family. Multiple applicable declarations
must agree. An existing actor marker and an explicit declaration must agree while both appear on
a migrated request. Portia checks the selected actor before permission checks and application
authorizers, and the request catalog reports the effective policy.

## Fail-closed request authorization

Every request registration has an explicit actor policy and enough authorization to protect
its business scope. Public access is explicit. Requests lacking required rules fail startup
and fail closed at dispatch in hosts without startup validation. A scoped permission still
checks the intended tenant or resource scope. A permissive fallback must never replace a
missing or failed scoped evaluator.

Keep the mandatory principal check first and the declared-permission shortcut next. Use one
request authorizer abstraction for application checks. Authorizers run in the registration
order within the application policy. Account membership, account grants, and step-up can be
composed there. If a step-up check depends on another authorizer, register the checks together
under the same feature policy. The outer boundary remains fail-closed even when assemblies
compose it independently. Keep the existing stage contract until all affected ingress paths
have an equivalent explicit ordering proof.

Applications can use the declared-permission shortcut to call the same policy with permission
and scope. Move reusable permission, resource and step-up checks behind that abstraction.
Preserve the ability to resolve a permission outside the token and to add tenant and resource
conditions. Missing configuration, indeterminate results, and denial each keep the handler
closed. An infrastructure dependency failure may return retryable unavailability.

Present one immutable view of the validated actor and its identity evidence for the whole
execution. Keep issuer, authentication, roles, claim multiplicity, and validated system
provenance. Make mutable copies explicit for APIs that require them. Authorization remains
before behaviors and guards. Denial telemetry stays at the corresponding boundary and avoids
exposing denied request data to business pipeline behaviors. A separately scoped service can
share application data between authorizers and handlers.

Accounts keeps one tenant membership check followed by its account-grant check. The permission
example retains its external permissions lookup. The step-up example keeps elevated identity
evidence immutable and delays access until its request-level check succeeds. Changing
registration order cannot make the handler run before these checks succeed.

This is a **000.026** composition and context migration. Replacing the immutable actor snapshot
can land independently if every consumer still receives equivalent trusted evidence. Compose the
new policy and qualify HTTP, MCP, trusted in-process, RPC and queue dispatch before removing the
old extension points. Exercise missing policy, missing resolver, tenant and resource mismatch,
stale privilege data, public and system isolation, cancellation, and denied streaming calls.

## One tenant directory for participation

| Decision | Owner |
| --- | --- |
| Which tenant the request addresses | The tenant input on the request. |
| Whether the actor may act in that tenant | The application authorizer and validated actor evidence. The application can use its actor tenant resolver. |
| Which tenants the application serves and which tenant workloads exist | One application tenant directory with a queryable snapshot and lifecycle watch. |
| Which process runs a tenant workload | The selected workload coordinator and its existing placement fences. |

Use the same tenant directory for admission and workload participation. For a fixed deployment,
Accounts registers the tenant once in `FixedTenantDirectory`. The request boundary and worker
coordinator both use this directory. A deployment can still apply a feature-specific
rule if serving an active tenant requires another decision. Granting actor membership through the
directory would conflate two authorities.

A dynamic directory reconciles a complete snapshot and an ordered watch, and published state
carries whether the observation is confirmed. A not-ready or interrupted directory returns
retryable unavailability for admission when it cannot confirm participation. Confirmed inactive
tenants do not start new work. Reconciliation cancels their owned workloads. Preserve the owner
and checkpoint on ordinary reactivation, unless the application explicitly replaces the
underlying data. Do not turn a stale cache into a permission grant. An application that requires
revocation at the instant of a write must obtain an authoritative outcome in that write's
consistency boundary.

Startup requires one unkeyed tenant directory when the application registers a tenant request.
Admission reads a complete snapshot unless the directory provides its own lookup. A partial
snapshot or failed lookup cannot admit a request, even if the target tenant appeared before
the interruption. Request actor and resource checks still run first. A worker rechecks
participation when it dispatches work accepted earlier.
