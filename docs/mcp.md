# Model Context Protocol

Portia exposes deliberately selected application requests as Model Context Protocol tools, resources,
and prompts. MCP is an ingress adapter over `IRequestBus`: invocations use the same handlers, authorization, pipeline
behaviors, request context, result contracts, and event production as direct and HTTP dispatch.
It is not a second application model and does not route directly through Fitz or a read-model store.

## Declare tools with the application

Declare the tools an MCP entry point exposes in its composition. The Accounts MCP host uses the
same `GetAccount` request as the HTTP API and exposes it as an authenticated, read-only tool.
[Accounts MCP entry point](../example/src/Acme.Accounts.Host.Mcp/Program.cs)

Tool declarations can also be shared by multiple hosts that expose the same catalog.

```csharp
return services.AddPortia()
    .AddRequestHandler<GetAccountHandler>()
    .AddRequestHandler<DepositAccountHandler>()
    .AddMcpTool<GetAccount>(tool => tool.Authenticated())
    .AddMcpTool<DepositAccount>(tool => tool
        .DescribedAs("Deposits funds into an account.")
        .Destructive());
```

`AddMcpTool<TRequest>()` requires `IRequest` or `IRequest<T>` plus `ICallable`. The existing
`ICallable` marker gates RPC, queue, and MCP ingress; an HTTP route is opted in by its own `MapPortia*`
call. Declaring a tool
does not start a server, so the same shared setup remains safe in API, worker, test, and migration
hosts.

By default, the request's `Discriminator` name is the MCP tool name and its XML summary is the
model-facing description. The request's existing Portia JSON contract is the complete input schema.
`RequestRoute` stays transport-routing metadata and does not add synthetic MCP arguments.
MCP tool arguments must have an object-shaped JSON contract. A root converter makes the request
metadata opaque to the object-schema exporter, so Portia rejects it during host startup before
serving tools, even if the converter writes an object. Expose an object-shaped request contract for
the tool, such as a dedicated request with named properties and no root converter.
When a referenced contracts assembly does not publish XML documentation, Portia supplies a stable
`Invokes the {RequestType} request.` fallback; use `DescribedAs(...)` when that fallback is not
specific enough for a model to choose the tool confidently.

For generated tool metadata, enable XML documentation on the application and contracts projects.
Portia uses request summaries for tool descriptions and property summaries (or matching `<param>`
documentation when a property summary is absent) for input-field descriptions. For example:

```csharp
/// <summary>Finds an account by its identifier.</summary>
public sealed record GetAccount(
    /// <param name="AccountId">The account identifier to look up.</param>
    string AccountId) : IRequest<AccountView>, ICallable;
```

The generated JSON contract remains authoritative for field names and types. Property descriptions
follow its JSON property names, including `[JsonPropertyName]` and the configured naming policy.
Undocumented fields remain undocumented. Descriptions and MCP annotations help a client understand
the interface; they do not define authorization, validation, side effects, or expected business
failures. Document those on the request and its handler, and keep guards and authorizers responsible
for enforcing policy. Use `DescribedAs(...)` to override the generated request summary when needed.

Portia derives the read-only tool hint from `IReadOnlyRequest`. A destructive hint on a
read-only request fails during tool registration. A write can declare `.NonDestructive()` to
publish `destructiveHint: false`; `.Destructive()` publishes `true`. `.ClosedWorld()` publishes
`openWorldHint: false`; `.OpenWorld()` publishes `true`. Opposing declarations on one tool fail
during registration with the tool name in the error. Hosts select tools and their visibility
explicitly. Presentation options can supply other annotations.

```csharp
.AddMcpTool<DepositAccount>(tool => tool
    .Named("accounts.deposit")
    .Titled("Deposit funds")
    .DescribedAs("Deposits an amount into an existing account.")
    .Destructive()
    .Idempotent())
```

MCP annotations are client hints, never authorization or execution policy.
Portia never automatically retries commands, including tools marked `Idempotent()`.

Clients assign defaults when a hint is omitted. Portia preserves omission unless a request type or
tool option supplies a value:

| Omitted hint | Client default | Portia declaration |
| --- | --- | --- |
| `destructiveHint` | `true` | `.Destructive()` or `.NonDestructive()` |
| `openWorldHint` | `true` | `.OpenWorld()` or `.ClosedWorld()` |
| `readOnlyHint` | `false` | Derived as `true` from `IReadOnlyRequest` |
| `idempotentHint` | `false` | `.Idempotent()` |

The generated `McpToolRegistration` exposes nullable `ReadOnly`, `Destructive`, `Idempotent`, and
`OpenWorld` values. A host composition test can inspect these declarations and require an explicit
choice where the client's default is not suitable.

## Tool visibility

A tool is listed and callable only for callers its visibility allows. Choose one on the declaration:

```csharp
.AddMcpTool<GetAccount>(tool => tool.VisibleTo<AccountToolPolicy>())
.AddMcpTool<GetStatus>(tool => tool.Public())
```

- `Authenticated()` requires an authenticated caller, even on an endpoint that allows anonymous ones.
- `Public()` exposes the tool to anonymous callers.
- `VisibleTo<TPolicy>()` asks a registered `IMcpVisibilityPolicy`.

A tool that chooses nothing stays visible to every caller its endpoint admits, which is how tools behaved
before visibility existed. `MapPortiaMcp()` requires HTTP authentication by default, so on a default endpoint
that means authenticated callers; choose `Authenticated()` explicitly when the endpoint allows anonymous ones.
Resources and prompts differ: they must always choose.

`tools/list` returns only visible tools, and a call to a hidden tool fails exactly as a call to an unknown
name does, so a caller cannot learn that the tool exists. A policy that throws hides the tool; cancellation by
the caller is not swallowed. The policy runs once per tool for each `tools/list`, and once for each
`tools/call`, in that operation's service scope. Over stdio the caller is the actor from `IMcpActorProvider`.
Visibility only narrows discovery and invocation. The request's authorizers still decide every dispatch.

A composition test can enumerate `McpToolRegistration` from the host's services and inspect
`Visibility`, `VisibilityPolicyType`, and the nullable annotation values. `Default` identifies an
omitted choice, so a test can require an explicit declaration even when the endpoint's default
happens to be acceptable.
Inspecting these declarations requires no policy activation. Run list and call tests with
representative actors to prove the resulting visibility and authorization decisions.

Tools, resources and prompts share one policy contract. Implement the overload that receives an
`McpEntryDescriptor` to decide per entry from the caller's permissions:

```csharp
public sealed class AccountToolPolicy(IPermissions permissions) : IMcpVisibilityPolicy
{
    public ValueTask<bool> IsVisibleAsync(ClaimsPrincipal actor, McpEntryDescriptor entry, CancellationToken ct) =>
        permissions.CanAsync(actor, entry.RequestType, ct);
}
```

`McpEntryDescriptor` carries `Kind` (`Tool`, `Resource` or `Prompt`), `Name` (the tool name, the prompt name, or
the registered resource URI or template) and `RequestType`. The older overload without a descriptor still
works for policies that judge only the caller; an implementation that overrides neither hides every entry.

## Resources and prompts

Resources and prompts explicitly bind strings to an `IRequest<T>` that implements `ICallable`.
Portia dispatches that request through `IRequestBus` for every read or get. The registration's
visibility controls discovery and guessed lookups; the request's authorizers still control tenant
and object access. Each declaration must call `Authenticated()`, `Public()`, or
`VisibleTo<TPolicy>()`, where `TPolicy` is a registered `IMcpVisibilityPolicy`.

```csharp
.AddMcpResource<GetAccount, AccountView>("accounts://local/{account_id}",
    values => new GetAccount(values["account_id"]),
    resource => { resource.Authenticated(); resource.AsJson(); })
.AddMcpPrompt<GetAccount, AccountView>("review-account",
    values => new GetAccount(values["account_id"]),
    account => [new McpPromptMessage("user", $"Review {account.Name}.")],
    prompt => { prompt.Authenticated(); prompt.Required("account_id"); })
```

`AsText(mimeType, project)` and `AsBinary(mimeType, project)` also project resource results.
Fixed URIs and templates with whole path-segment `{name}` placeholders are supported. Prompts
declare required or optional string arguments. Missing or unknown arguments fail before binding.
Resources and prompts accept `Titled(...)` and `DescribedAs(...)`; resources also accept
`Named(...)` to set the catalog identity while retaining the registered URI or URI template.
Prompts keep their registered prompt name as identity. Use `Required(name, description)` and
`Optional(name, description)` to add model-facing argument descriptions.
Resources and prompts can be the only MCP declarations in an HTTP or stdio host. The catalog is
static; dynamic enumeration, subscriptions, and list-change notifications are not advertised.
Declare resources and prompts before calling `AddMcpHttp()` or `AddMcpStdio()`; adding them after
transport activation fails during configuration.
Resource lists and reads carry private, zero-TTL cache hints on the 2026 protocol.

## Streamable HTTP

Reference `Cntryl.Portia.Mcp.AspNetCore`, build the same application, and map one endpoint:

```csharp
var builder = WebApplication.CreateBuilder(args);
builder.Services.AddAccountsApplication(builder.Configuration, builder.Environment)
    .AddMcpHttp();

var app = builder.Build();
app.MapPortiaMcp().RequireAuthorization("agents");
app.Run();
```

The default endpoint is `/mcp` and the default HTTP mode is stateless Streamable HTTP. The optional
`AddMcpHttp(options => ...)` callback remains available for other SDK transport settings, but the
final session mode must remain stateless. Configuring a stateful mode fails validation during endpoint
mapping or host startup. Portia will enable stateful modes only after their cancellation path is
qualified. Portia also requires a fresh service scope for each operation, including in stateless mode;
this releases request-scoped application services after every call. Standard
ASP.NET Core endpoint conventions remain authoritative for authentication, authorization, host
filtering, and CORS. Portia uses the authenticated `HttpContext.User`; MCP arguments and metadata
cannot replace that principal. An unauthenticated caller stays anonymous: `IMcpActorProvider`
applies only to stdio. Authorization still runs inside `IRequestBus` on every invocation.
`MapPortiaMcp()` requires HTTP authentication by default. A host that intentionally permits
anonymous HTTP MCP calls must use `app.MapPortiaMcp().AllowAnonymous()`; individual resource and
prompt visibility and Portia request authorization still apply. `AddMcpHttp()` registers ASP.NET
Core authorization services, while the host supplies its authentication scheme.
The endpoint also honors `PortiaHttpOptions.MaxJsonBodyBytes`. As with generated HTTP endpoints, a
`POST` or `DELETE` from another browser origin returns 403 unless the CORS pipeline allows that
origin; see [cross-origin requests](http.md#cross-origin-requests).

That check does not stop DNS rebinding. A page on a host name an attacker points at your server's
address is same-origin with the endpoint it reaches: the browser sends `Sec-Fetch-Site: same-origin`,
and its `Origin` matches `Host`. An MCP endpoint that a browser can reach, including one on localhost
or a private network, must therefore set ASP.NET Core's `AllowedHosts` to the host names it serves.
`WebApplication.CreateBuilder` and `CreateSlimBuilder` already run host filtering from that setting,
but allow every host when it is absent or `*`, as the project templates ship it. With the setting
below, a request for any other host returns 400 before it reaches the endpoint:

```json
{
  "AllowedHosts": "agents.example.com;localhost"
}
```

## Standard input and output

Reference `Cntryl.Portia.Mcp`, register an `IMcpActorProvider`, and activate stdio:

```csharp
builder.Services.AddAccountsApplication(builder.Configuration, builder.Environment)
    .AddMcpStdio(options => options.UseLocalDevelopmentActor());
await builder.Build().RunAsync();
```

Stdio has no authenticated HTTP principal, so actor selection is explicit and fails closed when no
provider is registered. `UseLocalDevelopmentActor()` is intentionally named and documented as a
single-user development convenience; production hosts use `UseActorProvider<TProvider>()`. Protocol
frames use standard output; `AddMcpStdio()` routes the built-in console logger to standard error so
hosting diagnostics cannot corrupt the protocol stream.

Use [Portia host probes](application-setup.md#host-startup-and-probes) for MCP deployments. HTTP hosts can
map them alongside the MCP endpoint or on a management listener. Stdio hosts can evaluate the
same probes in process with `PortiaProbes`.

In the default stateless HTTP mode and over stdio, client cancellation flows through tools, resources,
and prompts to the dispatched request. Portia disposes the operation scope when cancellation ends the
call. The stable MCP SDK 2.4.0 fixes stdio cancellation notification ordering; the qualification
suite exercises each primitive on both supported protocol revisions. A timeout imposed by
`OperationDeadline` returns a sanitized failure. If the deadline interrupts an unconfirmed
event-stream commit for a tool call, the failure kind is `CommitOutcomeUnknown`. Caller
cancellation remains cancellation.
Stateful Streamable HTTP cancellation remains limited by the SDK's open [transport cancellation
work](https://github.com/modelcontextprotocol/csharp-sdk/pull/1377); it is not covered by Portia's
current qualification.

## Results and failures

`IRequest<T>` successes return an object-shaped `{ "result": T }` as MCP structured content and as
compact JSON text, keeping the result valid for every supported MCP protocol revision. A successful
`IRequest` returns a short success message. Expected Portia failures set MCP `isError`, carry the
message as text content, and report `kind`, `message`, and `isTransient` under the result's
`_meta["portia/error"]`, so a model can correct inputs and a client can decide whether retrying is
appropriate. A failure carries no structured content: the protocol requires structured content to conform
to the tool's output schema, which describes a successful result, and clients such as the TypeScript SDK
reject a failure that does not. Binding, missing-actor, and unexpected failures use stable `Binding`,
`Unauthorized`, and `Internal` envelopes. `CommitOutcomeUnknown` means the tool's write may have
committed. Reconcile the operation using its original business ID. The envelope marks it as
`isTransient: false` so callers can distinguish uncertainty from a retryable failure.
Portia does not disclose stack traces, claims, tokens,
routes, exception messages, or internal event data.

## Real consumer tests

Reference `Cntryl.Portia.Testing.Mcp` and connect through the same authenticated `HttpClient` your
application test owns:

```csharp
await using var mcp = await McpScenario.ConnectAsync(client, new Uri("http://localhost/mcp"));
var tools = await mcp.ListTools().ExpectExactly("accounts.get", "accounts.deposit");
var result = await mcp.When("accounts.get", new Dictionary<string, object?>
{
    ["account_id"] = accountId
}).ExpectSuccess();
var resources = await mcp.ListResources().ExpectExactly("accounts://current")
    .Inspect(items => Assert.Equal("application/json", Assert.Single(items).MimeType));
```

The scenario owns the official MCP client and transport but never disposes `client`. Catalog and
call snapshots contain detached schemas, descriptions, annotations, metadata, text and binary content,
structured JSON, and Portia's failure details (`Error`) for ordinary assertions. Resource reads retain
the server's `ttlMs` and `cacheScope` hints. `ExpectFailure(kind)` checks Portia's failure kind;
`ExpectResult(JsonTypeInfo<T>, callback)` requires success and inspects the typed `result` value.
Chained expectations and repeated awaits reuse the same protocol operation. Authentication is not a
scenario shortcut: configure it on the supplied HTTP client so ASP.NET authorization and Portia actor
resolution stay inside the test.

`McpScenario` also provides `ListResourcesAsync`, `ListResourceTemplatesAsync`, `ReadResourceAsync`,
`ListPromptsAsync`, and `GetPromptAsync` with detached resource and prompt snapshots. The fluent
`ListResources`, `ListResourceTemplates`, `ReadResource`, `ListPrompts`, and `GetPrompt` methods add
exact-catalog assertions and snapshot callbacks without replacing the async methods. For stdio tests,
`ConnectStdioAsync(StdioClientTransportOptions)` owns the official MCP client and its child process.

## Ingress limits

`ConfigureMcpLimits(options => ...)` can set `MaxResourceUriBytes`, `MaxPromptArgumentBytes`,
`MaxPromptMessages`, `MaxResultBytes`, and `OperationDeadline`. Defaults are 2 KiB, 64 KiB,
16 messages, 1 MiB, and two minutes. The existing HTTP request body limit remains in force.
If a configured URI limit is shorter than an existing resource URI or template, configuration fails
without changing the active limits.

## Current boundary

Portia does not map sampling, elicitation, `IStreamRequest<T>`, queues, notices, schedules,
or durable MCP tasks. Those concepts require distinct ownership and lifecycle contracts.

## Shared model descriptions

Standard `[Description]` on request types supplies the default tool description. Property
`[Description]` and literal `[Display(Description = ...)]` text flows into input and output schemas,
including nested contracts. The same attributes feed OpenAPI. `DescribedAs` and `DescribeProperty`
provide tool-specific overrides. See [contract descriptions](openapi-descriptions.md).

A tool can accept a `PageRequest` member and return `Page<T>`. MCP keeps the controls grouped
under the request member's JSON name. For a member named `Page`, the client can send
`{"page":{"limit":20,"includeTotal":true}}`. Carry `nextCursor` from the returned result into
the next call's `page.cursor` with the same query arguments.
[Shared paging contract](http.md#forward-paging)
