# HTTP endpoints

Call `AddHttp()` during composition; every `MapPortia*` endpoint requires it and mapping throws
without it. Call `MapPortiaOpenApi()` after building to expose OpenAPI 3.1 at
`/openapi/v1.json` and `/openapi/v1.yml`. Portia does not intercept ambient application creation.
Portia describes generated bindings while ordinary minimal-API endpoints remain governed by
Microsoft's standard generator. To download YAML:

```sh
curl http://localhost:5000/openapi/v1.yml --output openapi.yml
```

## Cross-origin requests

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
app.MapPortiaPost<DepositFunds>("/tenants/{tenant}/accounts/{account_id}/deposits");
```

A subdomain is a different origin, so it needs a CORS policy too. Behind a proxy that rewrites the
host, use `UseForwardedHeaders` so the `Origin` comparison sees the host the browser used.

The check is not DNS-rebinding protection: a page on a host name rebound to your server's address is
same-origin with it. Set ASP.NET Core's `AllowedHosts` to the host names the application serves when
browsers can reach it; [MCP endpoints](mcp.md#streamable-http) show the setting.

## Forward paging

Accept a `PageRequest` in a GET query and return `Page<T>`. Portia binds `cursor`, `limit`,
and `includeTotal` directly from the query string and lists them in OpenAPI. Omit `cursor` to
start at the beginning. The default limit is 50 and the portable ceiling is 200. Applications
can apply a smaller limit in request validation.

```csharp
public sealed record ListOrders(PageRequest Page) : IRequest<Page<OrderView>>, IReadOnlyRequest;

app.MapPortiaGet<ListOrders, Page<OrderView>>("/orders");
```

Return `items` in query order. A response has a `nextCursor` when more items are available and a
`total` when it was requested and can be supplied. A client carries `nextCursor` forward unchanged
with the same filters and ordering. Query authorization runs on every request. A cursor
issuer verifies whether it can continue the current query.

Use `SnapshotPaging.ReadPage` for a bounded, already ordered in-memory snapshot. Give it a
snapshot identity that includes the query's scope, filters, ordering, and revision. Changing that
identity invalidates earlier continuations. Cassie uses its own keyset cursor.
[Cassie typed pages](cassie-projections.md#page-typed-rows)

## Streaming responses

`MapPortiaGetStream<TRequest, TOut>` writes an incremental JSON array;
`MapPortiaGetSse<TRequest, TOut>` writes SSE. Both enumerate once and check the first
move before starting the response, so authentication/authorization failures become
401/403. A failure after streaming begins logs the error and aborts the response.
Cancellation and failures dispose the enumerator and its scope.

## Server-sent event streams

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

## Describing converter-backed JSON types

A JSON converter owns its wire representation. Portia cannot infer that an application collection
serializes as an array, or that a value object serializes as a string. Declare that representation
through `PortiaHttpOptions.OpenApiSchemaType` before the first OpenAPI document request:

```csharp
builder.Services.AddPortia().AddHttp(options =>
    options.OpenApiSchemaType = type =>
        type == typeof(ValueList<ItemSelection>) ? typeof(ItemSelection[]) :
        type == typeof(Money) ? typeof(string) : null);
```

Return `null` for ordinary serializer schemas. Both the converter-backed contract and its representation
(here `ItemSelection[]`) carry generated metadata: a converter-backed generic type brings its element type and
the element array with it. The representation is exported through Portia's configured JSON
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

## Request catalog and authorization metadata

After mapping routes, use `app.CreatePortiaRequestCatalog()` to inspect the HTTP host's request
inventory. In a worker or another host without HTTP, use `host.Services.CreatePortiaRequestCatalog()`.
The versioned JSON includes selected handlers, send-only registrations, declared transport routes,
and final HTTP path and method bindings. Typed PUT entries also name their selector and case.
The snapshot includes internal requests and routes excluded from OpenAPI. Use it for build
artifacts or composition assertions, and explicitly select the fields and entries if publishing it.

Set `options.OpenApi.IncludeRequestAuthorization = true` in `AddHttp` to emit the custom
`x-authorization` extension for mapped requests in JSON and YAML. A body-selected PUT includes
the extension on each case's schema. The extension describes the actor declaration, whether a
standard Portia actor policy applies, a static permission or a dynamic permission indicator,
and whether an application authorizer applies. ASP.NET supplies the OpenAPI credential
`security` requirements.

Use `AddScopedPermissionPolicy<TRequest, TResolver>(permissions)` to select named checks in the
same order as the other application authorization rules. Implement `IRequestPermissionScopeResolver<TRequest>`
to resolve a `RequestPermissionScope` with the kind and identity for the current request. A fixed check supplies
the kind, such as `system` or `account`, and Portia verifies that the returned kind matches it.
Register the application's `IScopedPermissionEvaluator` to evaluate each declared permission
against the request actor and the resolved scope. Portia requires every selected check to succeed
before running the handler. The request catalog and OpenAPI publish the same declarations under
`authorizerPermissions` without constructing the scope resolver or reading a resource.

```csharp
public static RequestPermissionPolicy<ChangeStatus> Permissions { get; } =
    new("status", request => request.Status, new Dictionary<string, RequestPermissionCheck[]>
    {
        ["suspended"] = [new("accounts:suspend", "system")],
        ["active"] = [new("accounts:reactivate", "account")]
    });
```

The selector is the name exposed to API callers. Its extractor reads the matching value from
the typed request. An unsupported value is a validation failure and the handler does not run.
For a body-selected PUT with a distinct request type per case, declare each type's checks
directly with `new(new RequestPermissionCheck("accounts:suspend", "system"))`. Clients can
use the declarations to inform affordances. Application tests can call `Permissions.Select(request)`
to inspect the checks and should dispatch through Portia to exercise enforcement. Use a separate
`IRequestAuthorizer<TRequest>` for additional access rules. `[RequiresPermission]` continues to
use `IPermissionEvaluator` for coarse-grained permissions.

When the request identifies a record whose scope is stored with it, declare the allowed scope
kinds with `ForRecord`.

```csharp
public static RequestPermissionPolicy<EditCard> Permissions { get; } =
    new(new RequestPermissionCheck("workspace:access", "workspace"),
        RequestPermissionCheck.ForRecord("cards:edit", "system", "tenant", "site"));
```

Portia evaluates the selected fixed-scope checks in declaration order before reading the record.
After they succeed, Portia passes a null kind to `ResolveScopeAsync` once. Return the card's stored
scope kind and identity, or a resolution error such as `NotFound`. When record existence is sensitive,
scope the lookup to records the caller is authorized to discover. The application owns that lookup
even when the fixed checks pass.

Portia compares the resolved kind ordinally against every selected record-scoped check. A kind
outside any declaration returns Forbidden before any record-scoped evaluation. Otherwise Portia
evaluates the record-scoped checks in declaration order. If the write requires the card to stay at
the checked scope, enforce that condition in the write that owns the card.

The request catalog and OpenAPI describe a record-scoped check with `name`, `scopeFromRecord`,
and `allowedScopeKinds`. A fixed check publishes `name` and `scope`.

## Choosing where the document is served

The routes are served only when the application explicitly calls `MapPortiaOpenApi()`.
Each `MapPortia*` call opts a request into HTTP. Declare `[RequestTransport("callable")]` and a request
route for RPC, then select the request in the receiving host. Serve the document in the environments where
clients should discover these routes.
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

## Split an API into named documents

Declare additional documents through `AddHttp`. Use ASP.NET Core's `WithGroupName` to put an
endpoint in its matching document. By default, ungrouped endpoints appear in every document.
Use a named `OpenApiOptions.ShouldInclude` filter when you want stricter membership.
[ASP.NET Core document grouping](https://learn.microsoft.com/en-us/aspnet/core/fundamentals/openapi/aspnetcore-openapi?view=aspnetcore-11.0#generate-multiple-openapi-documents)

```csharp
builder.Services.AddPortia().AddHttp(options => options.OpenApi.AddDocument("partner"));
var app = builder.Build();
app.MapGet("/partner/health", () => Results.Ok()).WithGroupName("partner");
app.MapPortiaOpenApi();
```

This serves `v1` and `partner` at `/openapi/{documentName}.json` and in YAML with either
`.yml` or `.yaml`. Portia also enriches documents registered directly with ASP.NET Core when
served by `MapOpenApi`, which uses the specification version selected in its matching ASP.NET
Core options. Declare those names with Portia as well to use the cached routes and YAML export.
Apply authorization to the document routes themselves when their descriptions are
restricted to a particular audience.

Each declared document uses Portia's descriptions and security schemes. Distinct operations
need distinct operation IDs across the documents served or exported by Portia. The same endpoint
can keep its ID in several documents. For changes to a finished document, use an
[OpenAPI Overlay](https://spec.openapis.org/overlay/latest.html).

## Export YAML to disk

To write the composed YAML document to disk without starting the web server, build the application,
map all endpoints, then call `WritePortiaOpenApiYamlAsync`. The call uses the same cached `v1`
document and YAML rendering as `MapPortiaOpenApi()`. Pass a declared name and path to export a
different document. These exports work before the OpenAPI routes are mapped.

```csharp
var app = builder.Build();
app.MapGet("/health", () => Results.Ok()).WithName("health");
await app.WritePortiaOpenApiYamlAsync();
await app.WritePortiaOpenApiYamlAsync("partner", "partner-openapi.yml");
```

The default output is `openapi.yml` in the current working directory. Pass a path for another
location; relative paths also resolve from the current working directory, and the destination's
parent directory must already exist. The first successful render captures the endpoint descriptions
shared with the HTTP OpenAPI routes. An export replaces the destination after the file is written.

On the first export or request, Portia composes the declared documents to check operation IDs
across them and caches the valid JSON and YAML per document. A document with a generation error
fails its own requests and can be retried.

`Cntryl.Portia.AspNetCore` supplies its HTTP-specific generator and interceptor namespace. Add
`Cntryl.Portia.Analyzers` separately when the application also uses Portia's general diagnostics and
typed-dispatch generator. Neither tooling package requires a manual `InterceptorsNamespaces` property.

```csharp
var builder = WebApplication.CreateBuilder(args);
builder.Services.AddPortia().AddHttp().AddAccountsFeature(tenant, builder.Configuration);
// AddAccountsFeature lives in Features/Accounts/AccountsPortiaExtensions.cs and registers
// DepositFundsHandler. Register persistence and application dependencies as above.
var app = builder.Build();
app.MapPortiaPost<DepositFunds>("/tenants/{tenant}/accounts/{account_id}/deposits");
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
public interface ITenantHeaderRequest
{
    string TenantId { get; }
}

builder.Services.AddPortia().AddHttp(http => http
    .FromHeader<ITenantHeaderRequest>(x => x.TenantId, "Tenant-Id"));

public sealed record GetOrders(string TenantId, int Page = 1)
    : IRequest<OrdersView>, ITenantHeaderRequest;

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
completed operation, a queue-capable endpoint with `OnResult` always runs synchronously: it does not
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

For a no-result request with `[RequestTransport("queue")]`, the exact `Prefer: respond-async` token selects queue
publishing and returns 202 with `Preference-Applied: respond-async` and a JSON request-ID
receipt. The request's declared authorization runs before it is accepted, so a caller who would
receive 403 synchronously receives 403 here too and nothing reaches the queue. The worker
re-validates the carried actor token and authorizes again when it runs the request. Async
publication requires a Bearer credential saved by successful authentication for the current
principal. A caller who sends an authorization header or authenticates by another scheme receives
400 if there is no matching Bearer credential. An anonymous caller without credentials runs
synchronously. The receipt confirms enqueue acceptance and supplies a
correlation ID. Crash recovery depends on the queue provider. Fitz can lose an accepted request on
broker crash because it persists queue changes in the background. See [choosing Fitz queue
delivery](fitz.md#queue-acceptance-and-crash-recovery).

Register an `IRequestQueuePublisher` and declare the request's `RequestRoute`. Portia uses the
declared route and derives a wildcard realm from the authorized `ITenantRequest.Tenant`.
When the declaration and tenant determine the route, map the endpoint with no routing options.
Use `QueueRouteValues` on a no-result endpoint to supply wildcard segments that remain open.

```csharp
app.MapPortiaPost<QueueOrder>("/tenants/{tenant}/orders/{order_id}", endpoint => endpoint
    .QueueRouteValues(http => new RequestRouteValues(
        Resource: http.Request.RouteValues["order_id"]!.ToString())));
```

Here `QueueOrder` implements `ITenantRequest` and declares a wildcard resource. HTTP publication
returns 400 before enqueueing if the resolver supplies a tenant realm or a fixed segment, or if
the declared realm conflicts with the tenant. For a wildcard realm on a request without a tenant,
derive the realm from the authenticated principal in the resolver. The queue provider validates
the concrete route it uses. Authentication schemes and token validation remain application-owned.

Code that publishes directly can select an initial delay and per-message TTL:

```csharp
await publisher.EnqueueAsync(command, new RequestQueueOptions(Delay: TimeSpan.FromSeconds(30), TtlHours: 24)
{
    RouteValues = routeValues,
    ActorToken = actorToken
}, ct);
```

Delay uses whole seconds and TTL uses positive hours. TTL starts at publication, including the
initial delay, and is preserved across redelivery. Omitting delivery controls uses the broker's defaults.
See [queue publication options](fitz.md#queue-publication-options) for identity propagation
and provider support.

Generated endpoints return the advertised RFC 9457 problem body for binding and execution
failures before a response starts. A database exception classified as transient by its provider
returns `503` with `transient: true` and `Portia-Transient: true`. Portia reports dependency
availability without resubmitting the operation. An unconfirmed event-stream commit returns
`500` with `type` set to `urn:portia:problem:commit-outcome-unknown`. Use the original business
operation ID to [reconcile the commit](aggregates.md#handle-concurrent-writes).
Once streaming output has started, Portia logs the failure and aborts the connection.
