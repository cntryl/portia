# Getting started

Portia targets .NET 11. Applications choose the runtime packages they need and can add
`Cntryl.Portia.Analyzers` independently for Portia diagnostics, code fixes, and compile-time
generation. `Cntryl.Portia.DependencyInjection` supplies registration APIs but does not require DI-free
Portia users to depend on it for tooling. `Cntryl.Portia.AspNetCore` includes its HTTP-specific
generator and depends on the runtime DI package. Add `Cntryl.Portia.Fitz` for Fitz storage/transports
and `Cntryl.Portia.Jwt` when inbound work carries JWT actor identities. `Cntryl.Portia.Cassie`
adds native SQL projection repositories through `AddCassie` and `AddCassieProjection`; see the
[Cassie repository guide](cassie-projections.md). Packages use the
cntryl GitHub Packages feed at `https://nuget.pkg.github.com/cntryl/index.json`.
Keep the `Cntryl.Portia.*` package family on one version and rebuild model and host projects
together. See [Fitz integration](fitz.md) for broker compatibility, queue behavior, and persistence.
Add the optional `Cntryl.Portia.Telemetry` package and call `AddOpenTelemetry().WithPortia()` when the
application wants Portia's traces, metrics, and structured logs registered with OpenTelemetry.
Portia does not select an exporter, resource, sampling policy, filter, endpoint, or credential.
Review the [scope](scope.md) page for what Portia supports and the
[design decisions](design-decisions.md) behind its operational boundaries.

The repository's `NuGet.Config` already maps `Cntryl.*` packages to that feed and reads its
credentials from the environment. Before `dotnet restore`, set your GitHub username and a
[classic personal access token with `read:packages`](https://docs.github.com/en/packages/working-with-a-github-packages-registry/working-with-the-nuget-registry):

```sh
export GITHUB_ACTOR=your-github-username
export GITHUB_TOKEN=your-classic-personal-access-token
dotnet restore
```

Do not commit the token. A 401 usually means the username/token is missing, expired, or is not a
classic PAT; a 403 usually means the token lacks `read:packages`, requires organization SSO
authorization, or the account cannot read the package. In GitHub Actions, prefer the workflow's
`GITHUB_TOKEN` when its repository has package read access; otherwise use a `read:packages`
classic PAT stored as an Actions secret.

## Concepts in one minute

A **request** asks the application to do work, and one selected **handler** authorizes and
executes that request. A **projector** consumes domain events to update application-owned read
models; a **reactor** consumes them to cause idempotent external effects. A **workload** is one
registered projector, reactor, or partition job running in its selected global or per-tenant
scope. A **stream address** identifies an ordered event stream by realm, area, and resource. A
**checkpoint** records how far a processor has committed progress so it can resume without
claiming uncommitted events.

## Define contracts and register components

```csharp
[Discriminator("consumer.business.deposit-account")]
[RequestRoute("consumer", "business", "*", "deposit")]
public sealed record DepositAccount(Uuid Id, int Amount) : IRequest, ICallable, IQueuable;

[Discriminator("Deposited")]
public sealed record Deposited(int Amount) : DomainEvent;
[Discriminator("Declined")]
public sealed record Declined(string Reason) : DomainEvent;

[PortiaJsonContext]
[JsonSourceGenerationOptions(JsonSerializerDefaults.Web,
    PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower)]
[JsonSerializable(typeof(DepositAccount))]
[JsonSerializable(typeof(Deposited))]
[JsonSerializable(typeof(Declined))]
internal sealed partial class BusinessJsonContext : JsonSerializerContext;
```

Portia uses snake_case for application JSON by default, including HTTP. Keep the source-generation
option aligned with that default. Use `ConfigureJson` only when the whole application deliberately
chooses a different convention or adds converters. Portia registers its options as a keyed service,
`PortiaServiceKeys.Json`, so a `JsonSerializerOptions` the application registers for itself never
changes Portia's wire format; resolve Portia's with
`GetRequiredKeyedService<JsonSerializerOptions>(PortiaServiceKeys.Json)`.

`PORTIA025` catches JSON roots that the generator can discover at compile time, and its code fix
adds the missing `[JsonSerializable]` entries, for one file or the whole project. A root's members
need no entries of their own: `System.Text.Json` generates metadata for every type reachable from a
declared root. Startup validation remains the defensive fallback for roots and resolver combinations
that cross compilation boundaries or otherwise cannot be proven statically.

Reference `Cntryl.Portia.DependencyInjection` in each assembly that registers handlers, authorizers,
request guards, pipeline behaviors, or routed requests. Add `Cntryl.Portia.Analyzers` to each project
that uses Portia's compiler tooling; it supplies the generator, diagnostics, code fixes, and interceptor
configuration.
Because libraries and applications can compose components across assemblies, Portia cannot prove
that every declared handler has been registered; the application composition root owns that
selection.

Registration calls are rewritten at the call site, so each one must keep its component type concrete.
Group registrations in ordinary, feature-local extension methods when that keeps application setup
clear. Inside the method, make each call explicitly, such as
`builder.AddRequestHandler<DepositAccountHandler>()`. Do not forward the type through a generic helper,
method group, or delegate; the generator cannot emit a typed descriptor for those forms. `PORTIA019`
reports unsupported call-site shapes that it can see at compile time. Calls hidden behind reflection
cannot be diagnosed at their call site.

Select handlers, authorizers, guards, and pipeline behaviors through the stable generic methods
`AddRequestHandler<T>()`, `AddRequestAuthorizer<T>()`, `AddRequestGuard<T>()`, and
`AddRequestPipelineBehavior<T>(order)`.
The generator replaces each call
with its typed descriptor and reports a compile error when the type does not implement that role.
Select projectors with `AddProjector<T>("T", ...)`. Select an ordinary single-event reactor with
`AddReactor<THandler, TEvent>(name, source)`, where the source selects global or per-tenant execution.

Registering a handler also registers its request's transport descriptor. A contract used only
by a sending application is inferred from strongly typed `SendAsync`, `StreamAsync`,
`EnqueueAsync`, `PublishAsync`, and `ScheduleAsync` calls.
Use `RegisterDynamicRequest<T>()` only when dynamic dispatch hides the concrete request type
from the compiler. The generator contributes domain events declared by the registering assembly
and external event types that assembly actually uses. Merely referencing a package does not add
all of its events to the application catalog. `AddEvent<T>()` remains a low-level escape hatch for
a type hidden from compile-time analysis.

A dispatch-only application therefore needs no component lambda:

```csharp
services.AddPortia();
```

Repeated identical registrations are idempotent; conflicting selected handlers or conflicting
stages for the same authorizer fail during registration. Multiple applicable authorizers and guards
each compose as an all-of pipeline. Unselected types are not added to the application.

Generated descriptors retain typed dispatch and permission expressions. There is no runtime
assembly scanning or reflection—the call-site generator emits concrete generic descriptors, so
the whole registration path is visible to the compiler and to trimming.

Applications may keep feature-specific `IServiceCollection` extensions as ordinary composition
helpers, but Portia no longer requires assembly wrappers around generated method names.

A scoped `IRequestBus` resolves the selected handler, authorizers, and guards from the current
scope. A handler may inject that bus to dispatch a different request. Authorization runs first, by
stage: principal authorizers, the declared permission, resource-access authorizers, then step-up
authorizers. Pipeline behaviors, guards, and the handler follow. [The request pipeline](request-pipeline.md)
shows the whole order and which gate fits which check. No application bus or runtime assembly scan is
required.

Authorization is independently composable. An `IRequestAuthorizer<TScope>` may target one
concrete request, a request-family interface, or `IRequestBase`; every selected authorizer whose
scope matches the concrete request runs before its handler. Register broad principal policy,
resource access, and step-up checks once with `AddRequestAuthorizer<T>(AuthorizationStage)`.
All applicable policies must succeed and the first failure short-circuits handling.

```csharp
public interface IAccountRequest : IRequestBase { Uuid AccountId { get; } }
public interface IMfaConfirmedRequest : IRequestBase;

public sealed record CloseAccount(Uuid AccountId)
    : IRequest, IAccountRequest, IMfaConfirmedRequest;

services.AddPortia()
    .AddRequestHandler<CloseAccountHandler>()
    .AddRequestAuthorizer<ActiveUserAuthorizer>(AuthorizationStage.Principal)
    .AddRequestAuthorizer<AccountRoleAuthorizer>(AuthorizationStage.ResourceAccess)
    .AddRequestAuthorizer<MfaConfirmationAuthorizer>(AuthorizationStage.StepUp);
```

Here `ActiveUserAuthorizer` implements `IRequestAuthorizer<IRequestBase>`, the account policy
implements `IRequestAuthorizer<IAccountRequest>`, and the MFA policy implements
`IRequestAuthorizer<IMfaConfirmedRequest>`. Registration order breaks ties within a stage;
authorization policy should otherwise avoid order-dependent side effects.

Request guards are asynchronous preflight for commands and result-bearing queries. Implement
`IRequestGuard<TScope>` for one concrete request, a request-family interface, or `IRequestBase`, and
select it with `AddRequestGuard<T>()`. Applicable guards run sequentially in registration order at
the innermost point of the behavior chain. The first failure skips the handler; query dispatch maps
the same `RequestError` into `Result<T>.Failure`. Successful guards do not replace or alter the
handler's result.

```csharp
public interface IClaimsTenantSlug : IRequestBase
{
    string TenantSlug { get; }
}

public sealed record CreateTenant(string TenantSlug) : IRequest, IClaimsTenantSlug;
public sealed record RenameTenant(Uuid TenantId, string TenantSlug) : IRequest, IClaimsTenantSlug;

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

services.AddPortia()
    .AddRequestHandler<CreateTenantHandler>()
    .AddRequestHandler<RenameTenantHandler>()
    .AddRequestGuard<AvailableTenantSlugGuard>();
```

Guards resolve from the current dependency-injection scope on every fresh dispatch or queue
redelivery. Cancellation and exceptions propagate. An uninitialized guard result throws an error
naming the guard. Streamed requests run guards before their first item. `AuthorizeAsync` does not
run guards. A behavior that
short-circuits without invoking its continuation skips guards because no handler executes. See
[the request pipeline](request-pipeline.md) for complete compilable recipes covering actor authorization,
permissions stored outside JWTs, reusable permission families, and stale read-model checks versus
authoritative aggregate invariants.

Pipeline behaviors wrap handler execution after every applicable authorization policy succeeds.
Implement `IRequestPipelineBehavior<TRequest>` for commands,
`IRequestPipelineBehavior<TRequest,TOut>` for queries, or
`IStreamRequestPipelineBehavior<TRequest,TOut>` for streams. A behavior can target a concrete
request or request-family interface. Lower orders are outermost; registration order breaks ties.
An authorization failure never enters the behavior chain. Every behavior must either return a
fully initialized `Result` or call its typed `continuation`; Portia names the responsible behavior
or handler when an uninitialized result crosses the framework boundary. A behavior may invoke its
continuation zero or one time and may not retain it after the behavior invocation returns. A
second, concurrent losing, or late invocation throws `InvalidOperationException`; awaiting before
the first call remains valid. The same rule applies to result-bearing and streaming behaviors.

For a successful `Result<T>`, `Value` has exactly the nullability declared by `T`.
`Result<string>.Value` is therefore non-nullable, while `Result<string?>.Success(null)` is valid
and exposes a nullable value. Reading `Value` from a failed result throws; reading any member from
`default(Result<T>)` throws because no outcome was produced.

Behaviors are where cross-cutting concerns belong: a transaction or unit of work around the
handler, an idempotency check, retry, caching, flushing an outbox, or logging that needs the
outcome as well as the input. Anything that must run *after* the handler has no other home —
`IRequestAuthorizer` runs before it and can only permit or deny. A behavior matched to a
request-family interface applies to every request in that family, so the concern is written once
rather than repeated per handler. A behavior selected by scope but unable to serve the dispatched
shape — a no-result behavior reached through a result-bearing dispatch — is skipped, not an
error.

```csharp
services.AddPortia()
    .AddRequestHandler<CloseAccountHandler>()
    .AddRequestPipelineBehavior<AccountAuditBehavior>(order: 100);
```

## Persist an aggregate

Use `Uuid.CreateVersion4()` for a new random identity, or `Uuid.CreateVersion5(namespaceId, name)`
when the same name must produce the same identity. `Uuid` supplies consistent UUID semantics and
deterministic version-5 generation that the target BCL API does not provide. It implements `ISpanParsable<Uuid>`,
`ISpanFormattable`, and `IComparable<Uuid>` by following the wrapped `Guid` behavior, so generic
binding and allocation-conscious formatting do not require an adapter. Portia orders events
using stream positions and aggregate versions; UUIDs do not define event order.

Construction always receives an explicit identity and defines its stream address:

```csharp
public sealed class Account : Aggregate
{
    public Account(Uuid id)
        : base(id, new EventStreamAddress("consumer", "accounts", id.ToString()))
    {
        On<Deposited>(ev => Balance += ev.Amount);
    }

    public int Balance { get; private set; }
    public Result Deposit(int amount)
    {
        if (amount <= 0)
            return RequestError.Validation("Deposit a positive amount.");
        RaiseEvent(new Deposited(amount));
        return Result.Success;
    }

    // An operation either changes state or records an audit, never both.
    public void Decline(string reason) => AuditEvent(new Declined(reason));
}
```

An `On<TEvent>` handler applies recorded facts during aggregate replay. Use event data to update state deterministically.
The aggregate method called by the command evaluates business rules and decides whether to raise the event.
`PORTIA108` warns about explicit throws and `Result`-returning calls in registered handler bodies.

A rejection is one expression: `RequestError.Validation`, `NotFound`, `Conflict`, `Forbidden`, and
`Unauthorized` build an error of that kind, and a `RequestError` converts implicitly to `Result` and
`Result<T>`. A value converts implicitly to `Result<T>`, so a query handler returns the value itself
on success and the error on failure.

Configure persistence once in the shared application setup:

```csharp
services.AddPortia()
    .AddRequestHandler<DepositAccountHandler>()
    .AddFitz(configuration.GetSection("Fitz"));
```

Inject the aggregate capabilities into a handler and construct the aggregate normally. `IAggregateReader` hydrates and `IAggregateWriter` persists:

```csharp
var account = await reader.HydrateAsync(new Account(id), ct);
if (account.Deposit(amount) is { IsSuccess: false } rejected)
    return rejected;
await writer.SaveAsync(account, context, ct);
```

`IAggregateExecutor` owns those mechanics so a handler only states intent. Aggregate methods decide
what happened and return a `Result`; the handler's operation makes one decision for everything the
operation produced. `AggregateOutcome.CommitOnSuccess(result)` covers the common policy, while
`AggregateOutcome.Commit(result)` and `AggregateOutcome.Discard(result)` express policies independent
of whether the result succeeded. Portia hydrates, invokes, and carries out that decision atomically:

```csharp
public sealed class DepositAccountHandler(IAggregateExecutor aggregates)
    : IRequestHandler<DepositAccount>
{
    public ValueTask<Result> HandleAsync(IRequestContext<DepositAccount> context, CancellationToken ct) =>
        aggregates.ExecuteAsync(new Account(context.Request.Id), account =>
        {
            var deposit = account.Deposit(context.Request.Amount);
            return AggregateOutcome.CommitOnSuccess(deposit);
        }, context, ct);
}
```

The result and the disposition remain independent, so all four combinations are valid: commit a
successful change, commit a denied operation's audit, discard an idempotent no-op, or discard a
rejected input. Committing when nothing is pending writes nothing. A commit failure — including an
optimistic-concurrency conflict — propagates instead of the proposed result, and is never retried.
After a discard the instance's pending records are cleared; if it had recorded any, its in-memory
state no longer matches its stream, so Portia refuses further use of that instance. Two durability
boundaries are two executions. Guards and authorizers take `IAggregateReader`, which hydrates but
cannot persist.

The same instance can be hydrated again later. Reads start at its committed stream
position and apply only newer raised events. A missing stream leaves it unchanged.
Save pending changes before refreshing; do not mutate the instance during hydration.
An exception from `Apply` discards the instance, including a missing handler or a custom override.
Further hydration, raising, auditing, and saving reject it; recover by constructing a fresh aggregate.
Complete-history validation runs before `Apply`, and validation failures remain retryable.
No aggregate factory or aggregate registration is required. Constructor dependencies
are passed by the application. See the
[shared API and worker setup](application-setup.md) for two deployments
using one application configuration.

A pending save contains raised events **or** audits. Raising applies state and
advances `Version` immediately. Auditing applies no state. Raised events append to
the aggregate's stable stream using `CommittedStreamPosition` for OCC. An audit
batch appends to a fresh UUIDv4 session stream in the same realm/area, retaining the
aggregate identity and state version in metadata. It cannot compete with a command
on the aggregate stream. A failed save retains pending events and its audit session
identity; a successful save clears pending changes. A new audit batch gets a new
session UUID. An audit before the first raised event leaves aggregate loading absent.

Do not emit or save concurrently on one aggregate instance. An OCC conflict throws
`EventStreamConcurrencyException`; Portia does not rerun business commands.
Generated HTTP and MCP ingress treat that commit-time exception as a safe, transient conflict:
HTTP returns 409 and MCP returns its structured `Conflict` result, both with a fixed message that
does not disclose stream addresses or storage errors. Clients should reload before deciding whether
to retry. When a caller needs the current aggregate version or revision, the application may catch
the exception in its handler, reload a fresh authorized aggregate, and return a transient
`RequestErrorKind.Conflict` with those application-safe details. It must not rerun the original
business command automatically or copy the event-store exception text into the response.

## Map HTTP endpoints

Call `AddHttp()` during composition; every `MapPortia*` endpoint requires it and mapping throws
without it. Call `MapPortiaOpenApi()` after building to expose OpenAPI 3.1 at
`/openapi/v1.json` and `/openapi/v1.yml`. Portia does not intercept ambient application creation.
Portia describes generated bindings while ordinary minimal-API endpoints remain governed by
Microsoft's standard generator. To download YAML:

```sh
curl http://localhost:5000/openapi/v1.yml --output openapi.yml
```

### Cross-origin requests

Browsers attach cookies to requests that another site starts, so Portia refuses a state-changing
request from another browser origin before it binds anything:

- `POST`, `PUT`, `PATCH`, and `DELETE` endpoints return `403 application/problem+json` when the
  browser reports the request as cross-origin, unless the application's ASP.NET Core CORS pipeline
  allows that origin for the endpoint. `GET` endpoints are unaffected.
- The browser's `Sec-Fetch-Site` header decides: `same-origin` and `none` are accepted. Without it,
  the `Origin` header must match the request's host and port. A request with neither header does
  not come from a browser and is accepted.
- CORS applies exactly as the pipeline configures it: `app.UseCors("policy")`, `RequireCors`, the
  default policy, and `[DisableCors]` decide trust the same way they decide response headers. A
  policy that allows any origin trusts every origin, so do not combine `AllowAnyOrigin()` with
  cookie authentication.

```csharp
builder.Services.AddCors(options => options.AddPolicy("spa", policy => policy
    .WithOrigins("https://app.example.com")
    .AllowCredentials()
    .AllowAnyHeader()
    .AllowAnyMethod()));
builder.Services.AddPortia().AddHttp();

var app = builder.Build();
app.UseCors("spa");
app.MapPortiaPost<DepositAccount>("/accounts/{id}");
```

A subdomain is a different origin, so it needs a CORS policy too. Behind a proxy that rewrites the
host, use `UseForwardedHeaders` so the `Origin` comparison sees the host the browser used.

The check is not DNS-rebinding protection: a page on a host name rebound to your server's address is
same-origin with it. Set ASP.NET Core's `AllowedHosts` to the host names the application serves when
browsers can reach it; [MCP endpoints](mcp.md#streamable-http) show the setting.

### Server-sent event streams

`MapPortiaGetSse` frames each item as one event. A `string` item is written as-is, since the body is
text and the document declares the item's own schema for it; anything else is written as JSON. A
payload containing line breaks becomes one `data:` field per line.

An idle stream emits a comment every `PortiaHttpOptions.ServerSentEventKeepAlive` (15 seconds by
default), which every client ignores and every intermediary counts as traffic. Set it to `null` to
send none:

```csharp
builder.Services.Configure<PortiaHttpOptions>(options => options.ServerSentEventKeepAlive = null);
```

Portia does not emit `id:` or `retry:`, so a client reconnecting after a drop resumes from wherever
the request's own parameters place it, not from a `Last-Event-ID`.

### Describing converter-backed JSON types

A JSON converter owns its wire representation. Portia cannot infer that an application collection
serializes as an array, or that a value object serializes as a string. Declare that representation
through `PortiaHttpOptions.OpenApiSchemaType` before the first OpenAPI document request:

```csharp
builder.Services.AddPortia().AddHttp(options =>
    options.OpenApiSchemaType = type =>
        type == typeof(ValueList<ItemSelection>) ? typeof(ItemSelection[]) :
        type == typeof(Money) ? typeof(string) : null);
```

Return `null` for ordinary serializer schemas. Register both the converter-backed contract and its
representation (here `ItemSelection[]`) in the application's `[PortiaJsonContext]` with explicit
`[JsonSerializable]` attributes. The representation is exported through Portia's configured JSON
metadata, so item property names, converters and recursive references use the same serializer policy.
Dictionary values, polymorphic derived properties, nested collections and response types receive
the mapping in both JSON and YAML documents. A nullable value type reuses its underlying type
mapping unless the application supplies a separate mapping for the nullable type. The
original property's requiredness, nullability and constructor default remain authoritative. Mapping
is only a documentation declaration; it does not change the converter or validate its behavior.
Compare actual runtime JSON with the schema in application tests. Missing representation metadata
fails document generation; a cyclic chain of type mappings is rejected. Documents are cached after
successful generation, so configure deterministic mappings at startup.

CLR `Type` values do not retain nullable-reference annotations on collection elements or dictionary
values. When a mapped converter represents nullable elements or values and the JSON metadata cannot
describe that, set `PortiaHttpOptions.OpenApiSchemaCollectionElementIsNullable` for that mapped
contract. Return `true` or `false` for the representation type; return `null` for contracts whose
serializer metadata already describes their value nullability. Unspecified collection elements are
non-nullable by default, so absent property metadata does not silently add `null` to a schema.

### Choosing where the document is served

The routes are served only when the application explicitly calls `MapPortiaOpenApi()`.
Publishing a schema is not itself a disclosure — every mapped endpoint is one the application opted
into with `ICallable` — but whether it should be publicly reachable is a deployment decision, so
call it only in the environments that should serve the document.
The application can instead map the composed document wherever it wants, with Portia's operation
IDs, parameters, and responses included. ASP.NET Core's own `MapOpenApi` composes it per request;
the caching described below applies to Portia's routes:

```csharp
builder.Services.AddPortia().AddHttp();
var app = builder.Build();
if (app.Environment.IsDevelopment())
    app.MapPortiaOpenApi();
// Or use ASP.NET Core's mapping behind the application's own policy:
app.MapOpenApi("/internal/openapi/{documentName}.json").RequireAuthorization("ops");
```

### Export YAML to disk

To write the composed YAML document to disk without starting the web server, build the application,
map all endpoints, then call `WritePortiaOpenApiYamlAsync`. The call uses the same cached `v1`
document and YAML rendering as `MapPortiaOpenApi()`, so the OpenAPI route does not need to be mapped:

```csharp
var app = builder.Build();
app.MapGet("/health", () => Results.Ok()).WithName("health");
await app.WritePortiaOpenApiYamlAsync();
```

The default output is `openapi.yml` in the current working directory. Pass a path for another
location; relative paths also resolve from the current working directory, and the destination's
parent directory must already exist. The first successful render captures the endpoint descriptions
shared with the HTTP OpenAPI routes. An export replaces the destination after the file is written.

Composing the document is not cheap: it walks every described endpoint and resolves a schema for
each parameter and response. Portia composes it on the first export or HTTP OpenAPI request and
reuses the rendered bytes.
Composition happens on first use rather than during startup, which keeps the cost off the critical
path of a host that never serves the document. A document that cannot be composed — a duplicated
operation ID, say — fails every request rather than being cached as a failure.

`Cntryl.Portia.AspNetCore` supplies its HTTP-specific generator and interceptor namespace. Add
`Cntryl.Portia.Analyzers` separately when the application also uses Portia's general diagnostics and
typed-dispatch generator. Neither tooling package requires a manual `InterceptorsNamespaces` property.

```csharp
var builder = WebApplication.CreateBuilder(args);
builder.Services.AddPortia().AddHttp().AddRequestHandler<DepositAccountHandler>();
// Register persistence and application dependencies as above.
var app = builder.Build();
app.MapPortiaPost<DepositAccount>("/accounts/{id}");
app.Run();
```

Request types carry no binding attributes; the binder looks for each constructor parameter in
turn and uses the first place that supplies it:

1. **Route** — a parameter matching a route token.
2. **Body** (POST/PUT/PATCH) — an object JSON body, or, when every body member is a string, enum,
   or `TryParse` scalar, an `application/x-www-form-urlencoded` or `multipart/form-data` form.
3. **Query** — the query string, for any string, enum, or `TryParse` scalar.

`Uuid` and `TenantId` are such scalars. A request declares `TenantId Tenant` and a route token
`{tenant}`, a query value, or a body member binds it; text that is not a realm segment is a 400 at
the boundary rather than an exception from the stream address inside the handler.

Body and query names are the JSON wire names. A value the body supplies — including an explicit
JSON null — wins over the query, so `POST /orders/{id}?dry_run=true` with a JSON or form body
works without changing the request type. Complex members bind only from a JSON body. Missing
nullable parameters become null, omitted optional parameters use their declared default, and
missing required values return 400. Explicit JSON null requires a nullable parameter. A blank form
field counts as missing for non-string members, a form Boolean accepts a checkbox's `on`, and an
absent required form Boolean is `false` because browsers omit unchecked checkboxes. Repeated values
for a form Boolean bind `true` when any is set, matching the hidden `false` field ASP.NET's
checkbox helpers add. Invalid
root/value kinds and repeated query or form values return 400.

The cascade is lenient at runtime, but OpenAPI describes body members as body members. When a
member belongs in the query string on a POST/PUT/PATCH — an option such as `dry_run` — declare it
where the route is mapped, and the request type stays unchanged:

```csharp
app.MapPortiaPost<UpdateWidget, string>("/widgets/{widget_id}", endpoint => endpoint
    .FromQuery(x => x.DryRun));
```

A `FromQuery` member binds only from the query string, is left out of the body schema, and is
described as a query parameter. The member must be a string, enum, or `TryParse` scalar that the
route does not already bind, and `FromQuery` cannot be combined with `OnBind`; mapping the route
throws otherwise.

A context value that belongs in an HTTP header, such as a tenant or region, is declared once for the
whole application. Define a contract in your own code, bind its member in `AddHttp`, and every
request that implements the contract reads that member from the header on every endpoint:

```csharp
public interface ITenantRequest
{
    string TenantId { get; }
}

builder.Services.AddPortia().AddHttp(http => http
    .FromHeader<ITenantRequest>(x => x.TenantId, "Tenant-Id"));

public sealed record GetOrders(string TenantId, int Page = 1)
    : IRequest<OrdersView>, ICallable, ITenantRequest;

app.MapPortiaGet<GetOrders, OrdersView>("/v1/orders");
```

The binding always applies. Mapping an endpoint that would bind the member another way — a route
token in the mapped pattern, `FromQuery`, or a different header — throws, as does a request that
has no scalar constructor parameter with the contract member's name. An endpoint that uses `OnBind`
owns its inputs and is unaffected.

For a header that only one endpoint reads, declare it where the route is mapped. Like `FromQuery`,
this form belongs to the default binder and cannot be combined with `OnBind`:

```csharp
app.MapPortiaGet<GetRegion, RegionView>("/v1/region", endpoint => endpoint
    .FromHeader(x => x.Region, "Region"));
```

Either way the header name is always explicit, and the member must be a string, enum, or `TryParse`
scalar sent as a single header value; a Boolean header is `true` or `false` whatever the body's
content type. The member is left out of the body and query schemas and described as an OpenAPI
header parameter with the same default and required rules as a query parameter. The name must be a
valid HTTP header name. `Authorization`, `Proxy-Authorization` and `Cookie` are refused; `Accept`,
`Content-Type` and `Prefer` are refused because OpenAPI or Portia already gives them meaning. A
bound request is queued and stored under `Prefer: respond-async`, so never bind any header that
carries a credential or token, including your own API-key or antiforgery headers.

A `FromQuery` or `FromHeader` member has exactly one source. On POST, PUT and PATCH, sending its
value in the JSON or form body returns 400 rather than being ignored, and a header member sent in
the query string returns 400 on every verb. GET and DELETE never bind members from a body, so a
body sent with them is not inspected.

A header is asserted by the caller. Binding a tenant from `Tenant-Id` does not prove the caller may
act for that tenant; authorizers decide that. Browser clients also need the header allowed by your
ASP.NET Core CORS policy (`WithHeaders` or `AllowAnyHeader`).

An absent body is treated as `{}` unless a required complex member needs it. Bodies are bounded
to 10 MiB by default; configure `PortiaHttpOptions.MaxJsonBodyBytes` through standard options
registration. Exceeding the bound returns `413 application/problem+json`. A body must declare a JSON
media type (`application/json` or a `+json` type) or, for scalar-only bodies, a form type; any
other declared type, or a body without a content type, returns 415. Browsers send JSON media types
cross-site only after a CORS preflight, but send forms and `text/plain` without one, so form
binding also requires antiforgery: when the application registers it (`AddAntiforgery()`), form
posts must carry a valid token or return 400, and without it form posts return 415 and OpenAPI
describes only JSON. An endpoint that authenticates without ambient credentials such as cookies
can accept forms without a token by calling `.DisableAntiforgery()`. These rules apply after the
[cross-origin check](#cross-origin-requests). Binary and
streaming request bodies, and bodies mixing complex members with form posts, are unsupported by
default binding.

Use the `configure` overload when a route needs more than default binding. `OnBind` is an
escape hatch that builds the request from `HttpContext`; declare what it reads with `Parameter`,
`Accepts`, or `NoInput` so OpenAPI stays accurate. `OnResult` runs after the business operation
and can set cookies or headers and return `null` to keep Portia's response, or return any
`IResult` (a redirect, say) to replace it. Declare replacement statuses with `Produces`:

```csharp
app.MapPortiaPost<SignIn, SessionToken>("/sign-in", endpoint => endpoint
    .Produces(StatusCodes.Status302Found)
    .OnResult((http, result) =>
    {
        if (!result.IsSuccess)
            return null;
        http.Response.Cookies.Append("session", result.Value.Value, new CookieOptions { HttpOnly = true });
        return Results.Redirect("/home");
    }));
```

The request still dispatches through `IRequestBus`, so authorization, pipeline behaviors, and
telemetry are unchanged; `OnResult` also sees failures. Because the hook shapes the response to the
completed operation, an `IQueuable` endpoint with `OnResult` always runs synchronously: it does not
honor `Prefer: respond-async` or advertise a 202 in OpenAPI.
Problem responses contain RFC 9457 `type`, `title`, `status`, `detail`, and `instance` members.
Expected request failures also include a Boolean `transient` extension and matching
`Portia-Transient` response header, preserving `RequestError.IsTransient` without inventing a
retry delay. Unauthorized results remain bodyless to avoid leaking authentication details and
send `WWW-Authenticate: Bearer`.
Query names are case-insensitive through ASP.NET Core's query collection, while repeated
scalar values are rejected as ambiguous.

JSON binding uses Portia's frozen source-generated JSON options, including application converters,
property metadata, and naming. Configure them before building the provider:

```csharp
builder.Services.AddPortia().ConfigureJson(options =>
    options.PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower);
```

Route/query scalars use invariant parsing. Mapping routes must be compile-time
constants; unsupported binding shapes produce `PORTIA016` diagnostics. Requests
remain independent of ASP.NET attributes.

For a no-result `IQueuable` request, the exact `Prefer: respond-async` token selects queue
publishing and returns 202 with `Preference-Applied: respond-async` and a JSON request-ID
receipt. The request's declared authorization runs before it is accepted, so a caller who would
receive 403 synchronously receives 403 here too and nothing reaches the queue. The worker
re-validates the carried actor token and authorizes again when it runs the request, so only a
caller with a Bearer credential is answered asynchronously; an anonymous caller's preference is
declined and the request runs synchronously. The receipt confirms enqueue acceptance and supplies a
correlation ID. Crash recovery depends on the queue provider. Fitz can lose an accepted request on
broker crash because it persists queue changes in the background. See [choosing Fitz queue
delivery](fitz.md#queue-acceptance-and-crash-recovery). To publish, register `IRequestQueuePublisher`
and supply wildcard route values explicitly on the endpoint:

```csharp
app.MapPortiaPost<DepositAccount>("/accounts/{id}")
    .WithPortiaRouteValues(context => new RequestRouteValues(
        Realm: context.User.FindFirstValue("tenant_id"),
        Resource: context.Request.RouteValues["id"]!.ToString()));
```

The request's configured concrete route segments remain authoritative. For a wildcard realm, derive
`Realm` from the authenticated principal in this resolver, as above, never from the request body: the
queue route decides which tenant's worker runs the request. A `null` realm fails the mapping. One
well-formed, nonempty Bearer credential may be carried to the queue
and is validated again when the work executes. Authentication schemes and token validation
remain application-owned.

Code that publishes directly can select an initial delay and per-message TTL:

```csharp
await publisher.EnqueueWithOptionsAsync(command, routeValues, actorToken,
    new RequestQueueOptions(Delay: TimeSpan.FromSeconds(30), TtlHours: 24), ct);
```

Delay uses whole seconds and TTL uses positive hours. TTL starts at publication, including the
initial delay, and is preserved across redelivery. Omitting options preserves `EnqueueAsync` behavior.
See [queue publication options](fitz.md#queue-publication-options) for identity propagation
and provider support.

Generated endpoints return the advertised RFC 9457 problem body for binding
and unexpected failures before a response starts. Once streaming output has started, HTTP
cannot replace it with a problem response; Portia logs the failure and aborts the connection.

## Run transports and components

Configure Fitz once and declare request workers from the selected handlers. Only a deployment
that calls `AddWorkers()` starts those workers:

```csharp
services.AddPortia()
    .AddRequestHandler<DepositAccountHandler>()
    .AddProjector<AccountProjector>("AccountProjector", WorkloadScope.PerTenant)
    .AddReactor<AccountReactor, MoneyDeposited>("AccountReactor", EventStreamPattern.ForTenant("accounts"))
    .AddFitz(configuration.GetSection("Fitz"), fitz => fitz.UseKvCheckpoints("kv://accounts/progress/reactors"))
    .AddWorkers();
```

The default `AddFitz()` declaration includes each RPC, queue, notice, and schedule transport exposed
by a selected handler, including when its callback only configures fleet membership. The first
`AddRpcWorkers()`, `AddQueueWorkers()`, `AddNoticeWorkers()`, or `AddScheduledWorkers()` call narrows
that default; later calls add transport kinds to the selection. Use `DisableRequestWorkers()` for a
workload-only deployment. An explicitly selected transport must match at least one selected handler
or worker startup fails before Fitz connects. Outbound-only inferred requests never become listeners.

Declare durable cron schedules in the same shared setup. They remain dormant in API-only hosts
and are upserted sequentially whenever a host that calls `AddWorkers()` starts:

```csharp
services.AddPortia()
    .AddRequestSchedule(new ReconcileAccounts(), new RequestScheduleSpec("0 */5 * * *"),
        RequestRouteValues.None, RequestActor.CreateSystem("account-scheduler"))
    .AddFitz(configuration.GetSection("Fitz"))
    .AddWorkers();
```

`AddRequestSchedule` is declarative desired state; commands and reactors continue to call
`IRequestScheduler.ScheduleAsync` for causal scheduling. Fitz uses the resolved concrete route as
the schedule and cancellation identity. Reapplying an identical definition keeps its firing cursor;
changing it at the same route uses Fitz's native last-write-wins upsert. Removing a declaration does
not cancel it: explicitly call `IScheduleClient.CancelAsync` with the concrete route. The native
client is available from DI for listing and administration over Portia's shared Fitz connection.
A durable schedule definition produces live, non-backlogged Fitz firing deliveries. Fitz queues
add reservations, acknowledgment and redelivery, with best-effort persistence in Fitz.
Applications that require crash-safe work admission need durable intent and recovery independent
of queue acceptance; see [queue acceptance and crash recovery](fitz.md#queue-acceptance-and-crash-recovery).

Keep Fitz connections long-lived and register an `IRequestActorValidator` for inbound work.
Fitz supplies the request serializers and creates a fresh dependency-injection scope for each
invocation or delivery.

### Advanced transport hosting

Applications that deliberately own individual consumers can construct `FitzRpcRequestServer`,
`FitzRequestQueueConsumer`, and the low-level runners directly. Do not combine manual hosting
with `AddRequestWorkers()` for the same routes.

Queue and notification hosting create a scope for each delivery, including nested
dispatch, and dispose it on completion, failure, or cancellation. `AddFitz(...)`, or
`UseFitzClient(fitz)` when the application owns the client as here, registers the request
deserializer and the `RequestTransportCatalog` that checks each request's declared transport:

```csharp
services.AddSingleton<IRequestQueueConsumer>(provider => new FitzRequestQueueConsumer(
    fitz.Queue, provider.GetRequiredService<IRequestDeserializer>(),
    "queue://consumer/business/account-id", provider.GetRequiredService<RequestTransportCatalog>()));
services.AddPortiaQueueRunner();
```

An `IQueuedRequestTerminalHandler` is optional. Use it to record or report terminal failures; its
successful return does not acknowledge the delivery. Portia abandons the delivery through native
NACK, with reservation expiry as a fallback for the default delay when NACK is unsupported.
Redelivery and dead-letter policy remain owned by Fitz. A callback may run again if Fitz
redelivers the same message, so make its effects idempotent.

For a business rejection, persist the authoritative rejection outcome and return `Result.Success`
once the queued request is fully handled. Return a failed result only while required processing is
incomplete. Fitz leaves the broker's reservation-attempt limit unset by default, so an
unacknowledged delivery can be redelivered indefinitely. Configure `FITZ_QUEUE_MAX_ATTEMPTS`
on the broker when the deployment needs a finite limit and best-effort dead-letter behavior.

Queue polling defaults to a five-second wait and one reserved item. Active work renews its Fitz
reservation. Abandoned requests remain unacknowledged and use NACK with the configured retry
delay. Set `QueueRunnerOptions.RetryDelay` through `services.Configure<QueueRunnerOptions>`;
null uses the visibility timeout, zero permits immediate redelivery, and a positive whole-second
duration defers it. An explicit delay requires provider support. Fitz controls expiration,
redelivery, and configured dead-letter policy.
Hosted stream failures reconnect after backoff. This does not
republish failed messages or add application retry counters.

Fitz accepts `FITZ_QUEUE_MAX_ATTEMPTS` as a positive `u32` value at broker startup;
an unset value keeps retries unlimited. This broker-wide setting is independent of
`QueueRunnerOptions.TerminalAttempt`. The .NET reserved-item contract still reports no durable
attempt count, so Portia rejects a positive `TerminalAttempt` at startup and leaves retry policy
to Fitz.
See [shared application setup](application-setup.md#worker-deployment) for the full boundary.

Projector and reactor passes use a separate bounded policy: failures leave the checkpoint
unchanged, retry with exponential backoff, and fault the worker with `WorkloadFailureException`
after ten consecutive attempts by default. Configure `FailureAttemptLimit` and
`MaximumFailureDelay` on the component's `WorkloadOptions`; successful passes reset the policy.

Register workloads in shared application setup, then activate the worker deployment:

```csharp
services.AddPortia()
    .AddProjector<AccountProjector>("AccountProjector", WorkloadScope.PerTenant)
    .AddProjector<PlatformSummaryProjector>("PlatformSummaryProjector", WorkloadScope.Global)
    .AddReactor<AccountReactor, MoneyDeposited>("AccountReactor", EventStreamPattern.ForTenant("accounts"))
    .UseSingleProcessWorkloads()
    .AddWorkers();
```

Workers need an `IWorkloadCoordinator`: `AddFitz(...)` coordinates these registrations across
replicas, and `UseSingleProcessWorkloads()` owns them all in a single worker replica; startup
fails unless exactly one coordinator is registered. `WorkloadScope.PerTenant` requires an
`ITenantDirectory` and a component pattern created by `EventStreamPattern.ForTenant(...)`;
`WorkloadScope.Global` requires `ForPattern(...)` and retains its exact realm and filters.
See [shared application setup](application-setup.md) for application identity and fleet coordination.

Inject ordinary application repositories into your processors. Projectors pass a repository
implementing `IProjectionStore` into `Projector` or `BatchProjector`. That repository implements
framework persistence and application operations. A single-event reactor registered with
`AddReactor<THandler, TEvent>` uses the host's `IProjectionCheckpointStore` and injects the services
it calls. Select one checkpoint store before activating workers. Name the data
contract `AccountReadModel`, the persistence/query object `AccountRepository`, and the event consumer
`AccountProjector`; the data contract carries values while the repository owns behavior.
Typed projector and reactor handlers receive `IProjectorContext<TEvent>` and
`IReactorContext<TEvent>` respectively, and return `ValueTask<Result>`. Projectors use
`context.Trigger` for the event and `context.Batch` for shared identity and rebuild metadata.
Permanent results fault the worker immediately; transient results and exceptions receive bounded
framework retries with fresh scopes and authoritative checkpoint reload.

Each worker pass uses a fresh scope. Projection changes and progress commit atomically
through `IProjectionBatch`. Single-event bases advance progress per event; batch bases
advance it after each successful bounded batch. Reactor effects remain at-least-once.
Persist the full checkpoint identity: component name, canonical pattern, and optional
rebuild ID. Reload authoritative progress after an uncertain commit. See the
[processor guide](projectors-and-reactors.md) for complete constructor examples.

The event-sourced tenant directory and tenant restarts default to one second and
accept `TimeProvider`. Each watcher owns independent progress. Failed active tenant
workloads restart in new scopes; removal and shutdown cancel execution and backoff.

## Rebuilds and fleet hosting

A rebuild uses an explicit generation ID:

```csharp
portia.AddProjector<AccountProjector>("AccountProjector", WorkloadScope.PerTenant, o =>
{
    o.Processing = new ProjectionRunOptions { RebuildId = "accounts-2026-09", MaxBatchSize = 512 };
});
```

The repository must use the complete checkpoint identity to select both data and progress.
A new ID has no checkpoint and starts at zero; reusing an ID resumes its committed batches.
Live processing has a null ID. Handlers still read `context.IsRebuild`, derived from the ID.
Keep live and rebuilt data separate; the application decides when and how to promote rebuilt
results. Do not seed rebuild progress from live progress.

Register workloads through the normal Portia worker activation and enable Fitz fleet coordination:

```csharp
services.AddPortia()
    .AddProjector<AccountProjector>("account-projector", WorkloadScope.PerTenant)
    .AddFitz(configuration, fitz => fitz.UseFleet(new FleetRunOptions
    {
        MembershipSelector = "lease://accounts/workers/*"
    }))
    .AddWorkers();
```

Each acquired shard lease runs that shard's projector and reactor workloads, each pass in its own
scope, until Fitz reports lease loss or shutdown through cancellation. The membership
area must not contain shard leases or unrelated leases. All workers in the fleet must use
identical selectors and the same `ShardCount`. An omitted worker ID becomes one UUIDv4 per run,
retained across reconnects; explicit IDs must be unique among live workers.

Membership and partition TTLs default to 30 seconds; positive fractional TTLs round upward to
whole seconds. Snapshot reconciliation defaults to one second. Rendezvous hashing gives stable
assignments with minimal movement on joins/departures, without guaranteeing equal counts.
Membership loss, or an inventory that no longer lists the worker, cancels its shard work; an
unavailable inventory keeps owned shards until their leases are lost. Membership faults retry after
a cancellable one-second backoff through `TimeProvider`. Logs and tracing report membership
faults and assignment changes.

## Authorization and streaming

Use `[RequiresPermission("orders:{OrderId}:read")]` and register an
`IPermissionEvaluator`. Add `IRequestAuthorizer<T>` for entity-specific decisions.
Every direct bus call supplies its actor explicitly; HTTP supplies `HttpContext.User`.
Transport actor validation happens inside the delivery scope.
Hosted startup fails before serving work if permission-protected handlers are selected without an
evaluator, including handlers contributed by another feature assembly. A host with no
permission-protected request does not require one.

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
Request types stay free of authorization attributes.

A request that acts within one tenant implements `ITenantRequest`, directly or through a request-family
interface, and the application selects `TenantRequestAuthorizer` once. Every such request is then
denied unless the actor's own tenant, resolved by the application's `IActorTenantResolver`, is the
tenant the request names; `ClaimTenantResolver` covers the common case of one tenant claim. A system
actor is exempt, so reactions and schedules act in any tenant. Hosted startup fails when the
authorizer is selected without a resolver.

```csharp
public interface IAccountRequest : ITenantRequest { Uuid AccountId { get; } }

[Discriminator("accounts.deposit")]
[RequestRoute("accounts", "account", "*", "deposit")]
public sealed record DepositFunds(TenantId Tenant, Uuid AccountId, long AmountCents)
    : IRequest, ICallable, IAccountRequest;

services.AddSingleton<IActorTenantResolver>(new ClaimTenantResolver("tenant_id"));
services.AddPortia()
    .RequireAuthorization()
    .AddRequestHandler<DepositFundsHandler>()
    .AddRequestAuthorizer<TenantRequestAuthorizer>()
    .AddRequestAuthorizer<AccountRequestAuthorizer>();
```

`TenantRequestAuthorizer` decides tenant membership only. Object-level access within the tenant,
such as whether the actor may touch this account, stays with the application's own authorizer.

`MapPortiaGetStream<TRequest, TOut>` writes an incremental JSON array;
`MapPortiaGetSse<TRequest, TOut>` writes SSE. Both enumerate once and check the first
move before starting the response, so authentication/authorization failures become
401/403. A failure after streaming begins logs the error and aborts the response.
Cancellation and failures dispose the enumerator and its scope.

## Use the maintained consumer fixture

[CompleteWorkflowTests](../test/Portia.ConsumerTests/Requests/CompleteWorkflowTests.cs) assembles
two feature assemblies, scoped persistence, two reactors and two projectors. The
same business handler runs through direct dispatch, generated HTTP, real Fitz RPC
and queue delivery. It checks aggregate state, durable source and audit streams,
and derived results separately, against both event stores.

Use `AggregateScenario<T>` to inspect pending/committed changes and seed raised
history in business tests. Use `DomainEventSeed.Attach` to seed store events.
Neither requires reflection nor `InternalsVisibleTo`. Run the solution against
Docker Compose using the commands in the [README](../README.md).
