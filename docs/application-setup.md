# Shared application setup

Each entry point composes the Core features it serves. Accounts shares provider setup in
`Acme.Accounts.Host` and calls it from `Host.Api`, `Host.Mcp`, and `Host.Worker`. The worker calls
`AddWorkers()` to start processing.

## Choose packages

Follow the [feed setup](getting-started.md#configure-package-access). Select the runtime
packages for the application and keep their versions aligned.

| Application need | Package |
| --- | --- |
| Compose a host | `Cntryl.Portia.DependencyInjection` |
| Map HTTP endpoints | `Cntryl.Portia.AspNetCore` |
| Generate contracts and find composition errors at build time | `Cntryl.Portia.Analyzers` |
| Store event streams and use Fitz transports | `Cntryl.Portia.Fitz` |
| Keep read models in native SQL | `Cntryl.Portia.Cassie` |
| Validate delivered JWT actors | `Cntryl.Portia.Jwt` |
| Register framework traces, metrics, and logs | `Cntryl.Portia.OpenTelemetry` |

## Shared host composition

Register the features and adapters in one method that runs in every host. The worker calls
`AddWorkers()` on the returned builder. Register writer-only schema initialization with
`ConfigureWorker` so API and MCP deployments can use read-only projection credentials.
[Accounts composition](../example/src/Acme.Accounts.Host/AccountsApplication.cs) ·
[PostgreSQL schema setup](../example/src/Acme.Accounts.Host/Persistence/AccountsStorage.cs)

```csharp
var portia = builder.Services.AddAccountsApplication(builder.Configuration, builder.Environment);
portia.AddWorkers(); // In the worker entry point.
```

`AddFitz()` supplies one event store through `IEventStore`, `IDomainEventReader`,
and `IDomainEventWriter`, plus outbound RPC, queue, notice, and scheduling clients.
Portia's JSON event serializer is also available without Fitz.
By default, `AddFitz()` declares listeners for every transport exposed by selected handlers;
it does not start them in the API host. Multiple distinct queue routes create independent consumers.
Repeating an identical listener declaration has no additional effect. A callback that only configures
fleet membership retains the default listeners. The first transport-specific worker method narrows
the default and later methods add to that selection. Call `DisableRequestWorkers()` for a deployment
that hosts component workloads but no request listeners. Startup rejects any explicit transport
selector that matches no selected handler, before attempting to connect to Fitz.

Configuration can come from appsettings or normal .NET environment overrides:

```json
{
  "Fitz": {
    "Endpoint": "ws://localhost:4090/ws",
    "ApplicationName": "accounts"
  }
}
```

`Fitz__Endpoint`, `Fitz__ApplicationName`, and optionally `Fitz__Token` are the
corresponding environment names. The backend token authenticates the Fitz connection;
`IRequestActorValidator` separately validates the actor carried by a delivered request.
For rotating backend credentials, use the overload accepting Fitz's `ClientConfig`
and its `TokenProvider`. No permissive actor validator is registered automatically.

For JWT actors, `Cntryl.Portia.Jwt` supplies `JwtRequestActorValidator`. Give it the same
`TokenValidationParameters` as the API's JWT bearer authentication. It maps inbound claims the way
`JwtBearerOptions.MapInboundClaims` does by default, so a worker sees the same principal the HTTP pipeline saw;
pass `mapInboundClaims: false` when the API turns that mapping off, whether through
`MapInboundClaims = false` or globally through `JwtSecurityTokenHandler.DefaultMapInboundClaims = false`.

## Select application components

Handlers, authorizers, guards, and behaviors declare their roles through interfaces and take their dependencies
through constructors. Enable `Cntryl.Portia.Analyzers` where the component class is declared. A component
library can reference `Cntryl.Portia.Abstractions` and the analyzers without a hosting dependency.

```csharp
// Features/Accounts/AccountsPortiaExtensions.cs in Core
public static PortiaBuilder AddAccountsFeature(this PortiaBuilder builder, CheckpointIdentity balance) =>
    builder.AddRequestHandler<DepositFundsHandler>()
        .AddRequestAuthorizer<TenantRequestAuthorizer>(AuthorizationStage.Principal)
        .AddRequestAuthorizer<AccountRequestAuthorizer>()
        .AddRequestGuard<AccountTenantGuard>()
        .AddProjector<AccountProjector, IAccountProjectionRepository>(balance)
        .AddReactor<DepositReceiptReactor>("deposit-receipts", balance.Pattern);

// Shared application setup
var balance = new CheckpointIdentity("AccountProjector", EventStreamPattern.ForTenant("ledger"));
var portia = services.AddPortia().AddAccountsFeature(balance);
services.AddAccountRepositories(); // The Adapter's extension registers AccountRepository.
services.AddScoped<IAccountProjectionRepository>(scope => scope.GetRequiredService<AccountRepository>());
services.AddScoped<IAccountProjectionView>(scope => scope.GetRequiredService<AccountRepository>());
```

Core registers the projector and names its write port. The selected Adapter exposes a hosting
extension that registers its concrete scoped repository and provider services. Shared
application setup creates the checkpoint identity and supplies it to the Core registration
and the reader. It binds the write port and read port independently, so either can use a
different adapter.

Request role registrations work in feature extensions, generic helpers, and method groups.
Each call adds the selected role, even when one class implements several roles. Resource access
is the default authorization stage. Use `AuthorizationStage.Principal` for checks such as tenant
membership that must run before permission and resource access checks. Applicable policies and
guards must all succeed before the handler runs. Register behaviors with
`AddRequestPipelineBehavior<TBehavior>(order)`; lower orders wrap higher orders.

When a feature always enables a set of roles together, nest a marker class in its `PortiaExtensions` and
annotate each member with `[RequestGroupMember<Marker>(RequestComponentRole.Handler)]` or its
`Authorizer`, `Guard`, or `Behavior` role. Use `Stage` for an authorizer to override `ResourceAccess`
and `Order` for a behavior to override zero. Activate the marker with `AddRequestGroup<Marker>()`
in the feature's `PortiaExtensions` method. Adding a member then requires changing only the feature
source. Accounts selects its balance directory separately because only hosts with its read port can
serve it. Each membership names its role because one class can implement several, and activation
checks the whole selection before adding any service. When a host selects roles one at a time,
register those components directly instead. Both forms can be combined.
[Accounts composition](../example/src/Acme.Accounts.Core/Features/Accounts/AccountsPortiaExtensions.cs)

The compiler reports invalid concrete role selections and permission tokens it can see.
Portia validates the whole group before adding its services, including conflicting handlers,
authorizer stages, and behavior orders. Identical selections compose once. The generated metadata
supplies typed dispatch, scoped activation, and permission expressions. HTTP mappings, MCP tools,
and Fitz listener configuration still belong in the host's transport setup.

In a trimmed or NativeAOT host, an assembly's module initializer retains its generated request
components and their public constructors. That lets the host select roles through generic helpers
and method groups. A group marker resolves its generated members from the declaring assembly with
no assembly scan, including in a NativeAOT consumer.

Two Release `osx-arm64` publishes of `Portia.AspNetCore.NativeAotConsumer` with .NET SDK 11.0.100
both passed the smoke. Adding 37 unregistered handlers of the existing `SmokeExternalRequest` to
the already referenced `Portia.Json.Contracts` library grew the executable from 22,654,896 to
22,688,096 bytes (+33,200 bytes, 0.147%). The compiler maps (`IlcGenerateMapFile=true`) contained
no entries for those handlers in the baseline and 740 in the expanded build, including all 37
constructors and `HandleAsync` methods. The size increase depends on the components in the library.

Registering a handler also contributes its request's transport descriptor. For outgoing requests,
`AddPortia()` contributes transports inferred from typed send, stream, queue, notice, and schedule calls.
The generator applies shared event registrations once per builder and contributing assembly. This includes
the assembly's own declared events and external event types referenced by its component code. Use
`RegisterDynamicRequest<T>()` or `AddEvent<T>()` when runtime selection hides the type from analysis.
Call those two methods and `AddRequestPipelineBehavior<T>(order)` directly with a concrete type to
let the generator produce the registration. `PORTIA019` reports unsupported call sites for these calls.

## Protecting application data

When an API and a worker share protected records, register the protector, hasher, and chosen
key ring in their shared setup. Handlers take `IPayloadProtector` or `IKeyedHasher` through normal
constructor injection and reference `Cntryl.Portia.DataProtection.Abstractions`. The host
chooses its provider with `AddAwsDataProtection` or `AddDevelopmentDataProtection`. See [data protection](data-protection.md)
for AWS and Development registration and rotation.

## Reading application secrets

Register the chosen secret reader in shared setup for the hosts that use it. Code that reads
secrets takes `ISecretReader` and references `Cntryl.Portia.Secrets.Abstractions`. AWS hosts can
register the adapter with `AddAwsSecrets`. See [secrets](secrets.md).

## API deployment

Reference the shared project and `Cntryl.Portia.AspNetCore`. The HTTP package depends directly on
`Cntryl.Portia.DependencyInjection` for registration APIs and contains its HTTP-specific generator
and interceptor compiler configuration. Add `Cntryl.Portia.Analyzers` separately if the application
uses Portia's diagnostics and typed-dispatch generator.

```csharp
var builder = WebApplication.CreateBuilder(args);
builder.Services.AddAccountsApplication(builder.Configuration, builder.Environment);
builder.Services.AddPortia().AddHttp();

var app = builder.Build();
app.MapPortiaPost<DepositAccount>("/accounts/{id}");
app.MapPortiaOpenApi();
app.Run();
```

HTTP endpoints remain explicit and support the existing ASP.NET conventions. The API
can execute a command directly or publish work. Merely sharing the application
setup starts no queue, RPC, projector, or reactor worker. Configure HTTP authentication
and authorization using the application's normal ASP.NET setup.

For a create endpoint, opt into `Location` with a URI template and return a
`PortiaCreateOutcome<T>` from the handler. The outcome contract is in
`Cntryl.Portia.Abstractions`, so request contracts and handlers can use it without referencing
ASP.NET Core:

```csharp
app.MapPortiaPost<CreateAccount, PortiaCreateOutcome<Account>>(
    "/accounts",
    endpoint => endpoint.Created("/accounts/{account_id}"));
```

Return `PortiaCreateOutcome<Account>.Created(account)` after the create commits, or
`Repeated(account)` only after the handler confirms that the earlier request is
semantically identical. The first response is 201; the repeat is 200. Both serialize
the same `Account` payload and include the same `Location`. A placeholder resolves in this
order: a parameter in the full route, including route groups; a readable public member of
the bound request; then a readable public member of the payload. For example,
`{account_id}` can match `AccountId`. Member matching ignores case and underscores. Portia
escapes each substitution as a URI path segment. A missing or empty route or request value
returns 400 before invoking the handler. Payload members are known when the endpoint is
configured, so a placeholder that matches no route, request, or payload member is rejected
at startup. If the handler returns a successful create whose selected payload member is
missing or empty, Portia reports a server error after dispatch; it cannot turn that result
into a pre-write 400 because the handler may already have committed the create.

When the response has no useful payload, use the non-generic `PortiaCreateOutcome` and
return `Created()` or `Repeated()` from the handler. It returns 201 or 200 with `Location`
and no response body. OpenAPI declares both statuses without a content schema. `Created`
accepts only handlers that return
`PortiaCreateOutcome<T>` or `PortiaCreateOutcome`; Portia rejects a mismatched type when the
route is configured.

`AddHttp()` registers the HTTP services every `MapPortia*` endpoint requires, including the CORS
integration behind [cross-origin protection](http.md#cross-origin-requests), and
explicitly registers Microsoft's `v1` OpenAPI 3.1 document before the provider is built. `MapPortiaOpenApi()` explicitly maps `/openapi/v1.json` and `/openapi/v1.yml`; omit it or map
ASP.NET Core's document on another path when the schema should not be public. See
[choosing where the document is served](http.md#choosing-where-the-document-is-served).
Registration and mapping are idempotent across
route groups and multiple Portia endpoints and add no hosted service. `AddPortia()` itself adds
only the host-neutral startup validator described below; it does not activate transport or
component workloads. Security schemes are application-owned and are not inferred from
authorization metadata.
The first document request materializes the complete endpoint composition, and the rendered bytes
are reused for the life of the process; endpoints are fixed once the host starts. This catches
operation-ID collisions across route groups, feature assemblies, ordinary endpoints, and document
transformers without making an unavailable specification fatal to application boot; excluded
endpoints do not participate. A composition that fails is not cached, so the collision is reported
on every request until it is resolved.

## Host startup and probes

Compose the API, MCP, and worker normally. Hosts can launch before Fitz or Cassie. HTTP listeners
bind first so the load balancer can reach the probes while Portia waits. An otherwise-authorized
request to a Portia API or MCP HTTP endpoint receives `503` before dispatch or session creation.
Workers wait before registering RPC, ensuring schedules, acquiring leases, or starting workloads.
MCP stdio waits before accepting protocol input and writes startup diagnostics to stderr.

```csharp
builder.Services.AddPortiaProbes()
    .AddReadinessCheck<SystemAccessReady>("system-access");

// On an API, MCP HTTP host, or worker with a management HTTP listener.
app.MapPortiaProbes(readinessPath: "/healthz").AllowAnonymous();
```

| Path | Healthy when |
| --- | --- |
| `/startupz` | Host startup has completed. This stays healthy for the life of the process. |
| `/livez` | The process can answer the probe, including during provider outages and drain. |
| `/healthz` | Startup has completed and each required dependency and readiness check is healthy. |

GET and HEAD return 200 or 503 with an empty body and `Cache-Control: no-store`. The default
readiness path is `/readyz`. Apply ASP.NET Core endpoint conventions to restrict probe access.
Use `AllowAnonymous()` when the load balancer sends unauthenticated probes. Custom health handlers
can call `PortiaProbes.CheckAsync(PortiaProbeKind.Readiness, ct)` and keep their response format.

`AddFitz()` and `AddCassie()` declare requirements named `fitz` and `cassie`. Fitz checks its
authenticated SDK connection and its coordination connection where required. Cassie runs
`SELECT 1` and initializes its schema before admitting work. Portia retries transient failures
in the built-in metadata step within the startup budget. An application schema callback runs once
during hosted startup and its failure stops startup. Borrowed Fitz clients must be connected by
their owner.

```csharp
var portia = builder.Services.AddPortia();
portia.RequireDependency<PartnerApiCheck>("partner-api");

builder.Services.Configure<PortiaStartupOptions>(options =>
{
    options.Timeout = TimeSpan.FromSeconds(60);
    options.CheckTimeout = TimeSpan.FromSeconds(5);
});
```

Implement `IStartupDependency.CheckAsync(ct)` as one cancellable attempt using scoped DI.
Return `Ready`, `TemporarilyUnavailable`, or `PermanentlyFailed`. Every requirement must report
ready in the same pass. Portia retries temporary failures with capped jitter, stops immediately on
permanent failures, and reports pending names when the budget expires. An attempt that outlives its
timeout keeps its scope and cannot overlap another attempt for that requirement.

Use `RequireDependency<MyFitzCheck>("fitz")` to replace the default Fitz check in either
registration order. `RemoveRequiredDependency("fitz")` also skips Portia's automatic provider
setup. The application then owns connecting or initializing the provider before it can be used.

Use the normal `AddWorkers()` setup for workers. After startup, readiness rechecks required
dependencies and runs ordinary `AddReadinessCheck()` registrations. An ordinary readiness check
can wait for a committed bootstrap outcome or projection without blocking the worker that produces
it. Tenant-specific conditions belong in the affected operation's guard or authorizer.

### Worker fleet readiness

The readiness probe reports whether a replica can participate in work. It evaluates local host
lifecycle, required dependencies, assigned bootstraps, and application readiness checks.

| Observed state | Built-in readiness |
| --- | --- |
| Host is starting or draining | Unhealthy. A stopped process gives no probe response. |
| A required dependency is unhealthy or an assigned bootstrap is pending or failed | Unhealthy. The worker can still run the work needed to recover. |
| Local checks pass while the worker joins, owns no shards, or hands off shards during rebalance | Healthy. Membership settling, shard grants, and partition handoffs have their own lifecycle. |
| Local checks pass while a processor catches up, retries, or has a durable block | Healthy. Inspect checkpoint progress and processor status for that workload. |

Fleet capacity is a separate observation. Compare the expected shard set with the live lease
inventory, then verify relevant processor checkpoints are advancing or caught up. Admission
pressure and overdue handoffs are visible in `portia_worker_runtime` health data. The
`portia.workload.ready` metric records a processor's first catch-up in each ownership callback.
Any application that needs a specific committed outcome before serving traffic can register a
readiness check for that outcome. Keep a ready replica eligible for orchestration and use fleet
coverage and checkpoint progress to decide whether a rollout has converged.

## Worker deployment

Queue redelivery remains broker-owned below `QueueRunnerOptions.TerminalAttempt`, or indefinitely
when no threshold is configured. A positive threshold requires a transport-reported durable attempt
count. Fitz's wire protocol reports no queue attempt count, so a Fitz queue worker configured with
a positive `TerminalAttempt` fails during startup instead of silently retrying forever. Actor-validation failures
and non-transient handler results remain intrinsically terminal. Malformed, incomplete, wrong-kind,
invalid-metadata, and invalid known-contract request payloads always use `DeserializationFailure`.
Any readable unsupported integer envelope version is classified as retryable before that version's
remaining fields are inspected. Unknown contract/version pairs and unclassified read failures are
also retryable, becoming `RetryLimitReached` only at a durable threshold. An
`IQueuedRequestTerminalHandler` is optional and observes a terminal failure; its
successful return does not acknowledge the delivery. Portia abandons the reservation, leaving
redelivery and dead-letter policy to the transport. The Fitz adapter uses native NACK with retry
delay, falling back to reservation expiry for the default delay when NACK is unsupported.
The callback receives `QueuedRequestTerminalReason` plus the original
request, metadata, invocation, attempt, error, and exception. Because the transport
may redeliver a terminal failure, callback effects must tolerate replay. Callback
failure uses `TerminalHandlerFailureException` and leaves the delivery unacknowledged.
Record an expected business rejection as an authoritative business outcome. For queued work, return
`Result.Success` once that outcome is durably recorded, even when it rejects the requested
operation. `Result.Failure` means required processing is incomplete and leaves the delivery
unacknowledged. Validation policy belongs to the application rather than a separate framework
validation pipeline.

Fitz leaves reservation retries unlimited by default. Set `FITZ_QUEUE_MAX_ATTEMPTS` to a
positive `u32` value at broker startup to select a finite reservation limit and best-effort
dead-letter behavior for every queue. Invalid values fail broker startup. This setting is
independent of `QueueRunnerOptions.TerminalAttempt`; the .NET reserved-item contract still
exposes no durable attempt count, so Portia rejects a positive `TerminalAttempt` for Fitz workers.
Retry policy remains provider-owned, and Fitz queue persistence is best effort as described in
the [Fitz integration guide](fitz.md#queue-acceptance-and-crash-recovery).

Configure retry visibility delay with ordinary options registration:

```csharp
services.Configure<QueueRunnerOptions>(options =>
    options.RetryDelay = TimeSpan.FromSeconds(10));
```

The value must be nonnegative whole seconds. Null uses Fitz's configured reservation visibility
timeout; zero permits immediate redelivery. An explicit delay must be supported by the provider.
A NACK releases incomplete processing and does not substitute for a recorded business rejection.
Publication can independently use
`EnqueueWithOptionsAsync` with `RequestQueueOptions` for initial delay and per-message TTL; that
TTL starts at publication and includes the delay. See [queue options](fitz.md#queue-publication-options).

Use the standard .NET worker host, referencing the shared project:

```csharp
var builder = Host.CreateApplicationBuilder(args);
builder.Services
    .AddAccountsApplication(builder.Configuration, builder.Environment)
    .AddWorkers();

await builder.Build().RunAsync();
```

`AddWorkers()` activates the declarations once. Declarations added after activation
are also included, provided all setup happens before the host is built. Either way,
`TryAdd*` calls in a declaration never override the application's own registrations.
Applications can declare other hosted services in shared setup with
`portia.ConfigureWorker("name", services => services.AddHostedService<MyWorker>())`.
The name is the declaration's identity: declaring the same name twice keeps the first
callback and ignores the second, so shared setup that runs in both hosts composes
without special-casing.

`AddRequestSchedule` follows the same activation boundary. Shared setup may declare cron-based,
system-identity requests in every deployment, but only `AddWorkers()` installs the startup service
that ensures them. Every worker replica safely reapplies definitions through the provider's native
route upsert. Declarations removed from setup remain durable until explicitly canceled.

Each hosted projector/reactor pass retries failures with exponential backoff beginning at its
`PollInterval`, capped by `WorkloadOptions.MaximumFailureDelay`. Ten consecutive failures stop the
workload by default; configure `FailureAttemptLimit` when registering it. A successful pass resets the
count, and so does any failure at a later position than the previous one. In a Fitz fleet the stopped workload is
suspended and its peers continue. With `UseSingleProcessWorkloads()` the worker faults with
`WorkloadFailureException`. Portia does not skip the failing event or advance its checkpoint past it,
because doing so would make a projection incomplete.
[When a processor fails](operations.md#when-a-processor-fails)

A worker reading a known event at a newer, unsupported schema version pauses the affected
projector or reactor and reports `waiting_for_event_schema`. The checkpoint stays at the last
confirmed position and the pause uses no failure attempts or processing permits. Other workloads
can continue on the worker. Deploy a reader that supports the required version before draining
the processor worker on the old host. From a deployment-owned control path, call:

```csharp
await host.Services.GetRequiredService<PortiaWorkerDrain>().DrainAsync(cancellationToken);
```

The drain stops that host's projector and reactor worker and joins its active work and
coordinator cleanup. The host can continue serving ingress. The compatible owner acquires
the normal lease and resumes from the saved checkpoint. If the coordinator cannot confirm
release, takeover follows the provider's normal lease expiry. A canceled wait leaves the drain
in progress. Calling again joins the same drain.

The API deployment can scale with HTTP demand, while worker replicas compete for
queue work and serve RPC. Infrastructure autoscaling configuration remains deployment-owned.
Notice subscriptions are fanout on each replica; scheduled delivery follows the
schedule's one/broadcast policy. Those transports are not interchangeable with a
competing queue. Non-transient scheduled identity rejection drops the firing. A thrown validator
failure or transient `RequestError` retries the live firing until validation succeeds or the host
stops, with delay doubling from one second to a 30-second cap. Retries wait off the route's read loop, so later
firings are validated and delivered meanwhile, and a retried firing can arrive after firings that fired
after it. Each listener shares up to 32 deferred slots between validation retries and queue
handoffs, capped by the worker's admission ceiling. The reader can hold one more firing while
waiting for a slot. A live subscription failure preserves deferred work and its capacity limit
across reconnects. Hosted retries use the registered `TimeProvider`, record every failed attempt,
and dispose a fresh scope each time. Caller cancellation propagates. Fitz schedule notifications have no
acknowledgment or redelivery handle, so process loss can still lose a firing that has already been
received. Work that requires crash recovery needs a queue provider with that guarantee or durable
application intent and a recovery mechanism. Fitz queue acceptance has best-effort persistence;
see [queue acceptance and crash recovery](fitz.md#queue-acceptance-and-crash-recovery).
For single-recipient schedules, an application can opt in to the
[schedule queue handoff](fitz.md#hand-off-single-schedule-firings-to-a-queue).

## Aggregate repository and startup validation

`AddPortia()` registers the scoped aggregate repository once, together with
`IAggregateReader` and `IAggregateWriter` views of that same instance and a scoped
`IAggregateExecutor`. The application constructs its aggregates and supplies their
constructor dependencies. [Aggregate decisions](aggregates.md)

It also registers a startup validator in every host. Resolving the configured JSON options and
`IDomainEventSerializer` at startup validates the default serializer's upcaster identities,
duplicates, and transition chains before an API-only host serves a request; replacing the domain
event serializer opts out of that JSON-specific policy. [Event evolution and rollout](event-evolution.md)
If any selected handler carries `[RequiresPermission]`, hosted startup also requires a registered
`IPermissionEvaluator` and names every permission-protected request type when it is missing. The check examines
the completed cross-assembly registration graph without constructing a scoped evaluator. Direct
non-host composition is unchanged.
When `RequireAuthorization()` is enabled, hosted startup also lists every registered request type
that has no applicable authorizer, permission, or anonymous allowance, and rejects a custom
`RequestRegistry` that would bypass the requirement. Dispatch enforces the same requirement in
non-hosted compositions.

## Classifying request actors

Enable the standard actor policies at each host's composition root:

```csharp
services.AddPortia().RequireRequestActors();
```

Declare one actor marker per request, directly or through a request-family interface. The
request still declares its shape with `IRequest`, `IRequest<T>`, or `IStreamRequest<T>`.

| Marker | Principal admitted by the standard policy |
| --- | --- |
| `IPublicRequest` | An anonymous or signed-in principal. Any applicable permission, resource, or signed-link checks still apply. |
| `IAuthenticatedRequest` | Exactly one authenticated identity with a nonblank, unambiguous subject and issuer. An attributable Portia system principal qualifies. |
| `ISystemRequest` | An attributable Portia system principal recognized by `RequestActor.IsSystem`. |

These policies use the principal supplied by the host after credential validation. Request-specific
authorizers continue to enforce access to the requested operation or resource. The framework uses
the same subject and issuer for admission and event attribution. A principal with multiple
authenticated identities or conflicting subject claims cannot be recorded as a single actor.

Select transport independently. A local system command needs only its handler. Add `ICallable`
to enable a remote call, with the route and registration required by the transport. Use
`ISchedulable` for a scheduled system command. Add `<PortiaRequireRequestActor>true</PortiaRequireRequestActor>`
to a contracts project's MSBuild properties to report missing or conflicting actor markers as
`PORTIA033` at build time.

When migrating application-owned markers, bind requests and custom authorizers to the Portia
interfaces together. Preserve application-specific registrations in existing composition helpers.
Tests that discover application contracts by assembly should use a type defined in the application.

## Declaring read-only requests

Add `IReadOnlyRequest` to a unary or streaming query alongside its usual Portia request interface.
A handler for a marked request receives `PORTIA034` if it depends on `IAggregateExecutor`,
`IRequestBus`, `IAggregateWriter`, or `IDomainEventWriter`. This includes `IEventStore`, which
implements the event writer. The same diagnostic reports calls to open or commit a projection
write batch in the handler. Give the handler a read-only repository interface. Application-owned
store interfaces and behavior behind those interfaces remain an application responsibility.

`MapPortiaGet`, `MapPortiaGetStream`, and `MapPortiaGetSse` require the marker under `PORTIA035`.
When an existing GET intentionally records a side effect, declare `[AllowGetSideEffects]` on that
request. That opts out of the GET mapping check. Use POST for ordinary commands. Authorization and validation still run through the
normal request pipeline.

The Accounts example maps `GetAccount` as a read-only request backed by `IAccountReadRepository`.
When the MCP host exposes that request, Portia derives the read-only hint from the same marker.

## Register a projection store under several ports

Use `AddProjectionStore` when Portia composition owns the store factory. Every listed port resolves
from the same scope as the concrete store. If an adapter already registers a scoped store, use
`ExposeProjectionStore<TStore>` to fill ports that application code has not supplied. Call it in
the adapter's own hosting extension, so each host names the adapter once and the port list stays
beside the type that implements it. Keyed registrations remain independent. `HasPort<TPort>()`
reports whether an unkeyed port is configured.

```csharp
builder.ExposeProjectionStore<AccountRepository>(typeof(IAccountProjectionRepository), typeof(IAccountProjectionView));
```

## Projectors and reactors across worker replicas

### Budget connections

Subtract reserved connections and peak use by APIs, administration, and other clients from
the database limit. Divide the remainder by the maximum simultaneous worker count, including
rolling deployments. Allow for one separate preparation connection per shared Cassie database
and any other connections held outside passes. For example, 64 connections less 16 reserved
or used elsewhere leaves 16 per replica across three workers. With one connection per pass
and one for preparation, start with a ceiling of 15. Set application pools separately. Portia
warns when the configured worker ceiling exceeds a known Cassie pool maximum and leaves it unchanged.

```csharp
portia.AddReactor<SendReceipt>("receipts", EventStreamPattern.ForTenant("orders"),
    options => options.Dependencies.Add("receipt-sms"));
portia.AddWorkers(options => options.MaxConcurrentPasses = 15);
```

Use one stable name per shared provider across replicas. Keep tenant IDs and secrets out of
names. The built-in names are `events`, `projections`, and `operations`. For Fitz sends, declare
`fitz.queue`, `fitz.notice`, or `fitz.schedule` to apply explicit full or busy responses to the
corresponding dependency. Each worker adapts on its own. Fleet coordination uses only Fitz leases,
so its connection needs no KV, queue, or stream access. [Worker
admission](workload-execution-design.md#dependency-admission)

Workload registration belongs in shared setup. Typed projectors and reactors take their scope
from the source pattern:

```csharp
// Core feature file: Features/Accounts/AccountsPortiaExtensions.cs
var ledger = EventStreamPattern.ForTenant("ledger");
var balance = new CheckpointIdentity("AccountProjector", ledger);
builder.AddProjector<AccountProjector, IAccountProjectionRepository>(balance)
    .AddReactor<DepositReceiptReactor>("deposit-receipts", ledger);

// Shared application setup
services.AddScoped<IAccountProjectionRepository, AccountRepository>();
```

A source pattern from `EventStreamPattern.ForTenant(...)` creates an independently owned workload
for each active `ITenantDirectory` entry; Portia binds that template to the tenant ID before
constructing a checkpoint or reading, retaining its area and resource filters.
`EventStreamPattern.ForPattern(...)` creates one global workload and retains that exact realm.

A missing ID, an invalid source pattern, a conflicting registration, or a duplicate workload ID
fails during configuration. Repeating an identical registration is idempotent. A typed
projector uses its scoped write port as its `IProjectionStore`. Portia checks that exactly one
unkeyed scoped binding exists and that the adapter satisfies the store contract before processing.
The explicit ID is used both to coordinate ownership and as the hosted component's checkpoint identity;
for reactors it is also the stable effect identity, so changing a registration name is
a persistence migration. Projector options also accept `Processing`
(`ProjectionRunOptions`, including a rebuild ID) and a positive `PollInterval`. Intervals longer than a
timer supports, about 49 days, are rejected.

### Workload coordination

`AddWorkers()` runs every declared workload under one hosted service and fails at startup unless
exactly one workload coordinator is registered. `UseSingleProcessWorkloads()` registers an
`IWorkloadCoordinator` that
owns every workload in this process, which is correct only for a single worker replica; register a
distributed coordinator such as Fitz's instead of it before scaling workers past one replica.

Fitz implements `IWorkloadPartitionCoordinator` and consumes these same declarations. A custom
partition coordinator registers under the same interface. For each ownership grant, pass the
worker a snapshot function for the partition's `WorkloadPartition` and a `WorkloadOwnership`.
Return a new snapshot when its membership changes. Cancel `Stopping` and await the driver before
voluntarily releasing the partition. Cancel `Lost` as well when ownership ends any other way, so work
that is stopping does not save progress that another worker may already have moved past. Portia schedules bounded passes using the snapshot and shared worker budget.
Component workloads require either
`Fitz:ApplicationName` or an explicit `UseFleet(...)` only when the effective coordinator is Fitz;
request-only listeners and workloads using an application-supplied coordinator do not. The
application name separates applications sharing a broker. Keep it identical across the
application's replicas and distinct between independently deployed applications.
For a named fleet, `Fitz:ShardCount` accepts 1 through 65,536 and defaults to 256.
`Fitz:ReconciliationInterval` accepts a positive .NET TimeSpan in constant format, such as
`00:00:00.100` for 100 milliseconds. The default is one second. A shorter interval increases
membership refresh traffic. The environment overrides are `Fitz__ShardCount` and
`Fitz__ReconciliationInterval`.
Optional `fitz.UseFleet(...)` configures membership timing and an explicit membership
selector. Set a stable, unique `WorkerId` for each replica when the deployment can supply one.
The same ID preserves placement across reconnects, and every cancelled assignment needs a fresh
broker grant before work can resume. Workloads are owned through `ShardCount` shard leases (256 by default) in a separate
area from membership leases; a per-tenant workload's shard is derived from its tenant and a global
workload's from its name. Every worker and status caller of an application must use the same
`ShardCount`, and changing it requires stopping the whole fleet first, so
[choose it for the largest fleet you plan](performance-and-scaling.md#choose-a-shard-count). Fleet coordination (membership,
shard leases and owner probes) runs on its own connection so lease renewals never wait behind
processor traffic: `AddFitz` opens a second client from the same settings, and an application using
`AddFitz(client)` can supply one with `fitz.UseCoordinationClient(client)`; otherwise coordination
shares the borrowed client.

New membership settles for two reconciliation intervals by default. Each worker settles separately,
so one that keeps restarting does not hold up placement or takeover for the others. A worker that
leaves within 32 settle periods of arriving must stay up twice as long next time, up to that same
limit, before it is given work. A supervisor can restart a failing worker under a new ID, so while one
keeps failing, a worker with a new ID waits up to four settle periods. Set a stable `WorkerId` so the
full wait applies to the worker that is failing.

On a sustained join, each worker releases at most 16 shards per reconciliation. A released shard keeps
its lease until its work stops, and one slow shard does not hold up the rest. A worker that is asked to
stop leaves the fleet first, so peers take each shard as soon as it is released. Peers give a missing worker two
intervals to return before competing for its shards, and wait for a replacement that arrives in that
time to settle. The broker's lease still determines exclusive ownership.
An unavailable inventory preserves valid leases and pauses new assignments. Confirmed ownership
loss cancels work immediately.

Tenant additions become available for assignment. Removal cancels that tenant's work
at the next coordinator reconciliation; retained global and other tenant workloads
keep their ownership. Fleet membership changes transfer ownership between replicas.
Each owned workload pass receives a fresh DI scope and reloads its checkpoint.
The component's bound event-stream pattern must stay the same across those scopes, including
when notification subscriptions are unavailable and the worker polls instead. Terminal pass failures
retain their original diagnostic when notification cleanup also fails.

`AddBootstrap<THandler>` assigns startup logic through the same coordinator. Global handlers are
assigned by name. Per-tenant handlers are assigned with their tenant's projectors and reactors and
can inject `WorkloadContext` to get the tenant. Each attempt uses a fresh scope and shares
`PortiaWorkerOptions.MaxConcurrentPasses` with the worker's processor passes. Portia releases the
scope and its permit before retrying or waiting for reassignment, and releases the permit early for an
attempt that runs past `StallThreshold`. [Slow bootstraps](operations.md#slow-and-waiting-processors)

Use `options.AddPrerequisite<TPrerequisite>()` at registration to declare a scoped readiness check.
The assigned worker checks prerequisites before each attempt. It retries pending prerequisites,
confirmed contention, explicitly transient `Unavailable` results, and recognized transient provider
exceptions while it holds the assignment. The jittered retry delay starts at 250 ms and caps at
15 seconds. A terminal failure is logged with the bootstrap name, tenant
when applicable, attempt count, and failure kind. The assignment stays idle and other work
continues. Ownership loss cancels pending or active work. On reassignment, reuse the same business
identities and reconcile any uncertain commits through the authoritative command or store.
Worker readiness stays unhealthy while any locally assigned bootstrap is incomplete, including one that has
not had its first turn. The readiness data names up to five of them with their phase, stage, attempt,
reason, and elapsed seconds in the reported stage. Repeated attempts log event 2006 at attempts 1, 2,
4, 8, and so on. An exception that a process cannot recover from, such as running out of memory, stops
the worker.
`GetProcessorStatus` reports the owning worker's phase and next retry.

The default worker admission target uses available processors and memory headroom. An explicit
`MaxConcurrentPasses` sets the starting target and ceiling. Sustained memory or thread pool
pressure reduces local concurrency, workload starts, and the size of fresh processing passes.
Healthy samples restore capacity gradually. The worker retains its leases and subscriptions,
and replay preserves the recorded batch boundaries. Processor status shows the current target,
ceiling, running and queued passes, and the reason for the latest adjustment.

#### Size small Linux workers

On glibc-based images, try `MALLOC_ARENA_MAX=2` and measure peak usage and catch-up time with
your own workload. The setting limits glibc allocation arenas and applies to images such as
Ubuntu. Alpine uses musl and has its own allocator. A reported warm-restart comparison on
512 MiB Ubuntu workers observed about 45 MB less memory per worker after setting the arena limit.
[Worker measurements](https://github.com/cntryl/portia/issues/839)

On Linux, estimated headroom credits eligible clean filesystem cache. Shared memory stays charged,
including `shmem` from .NET JIT and loader mappings. Dirty and writeback pages stay charged too.
When cache statistics are unavailable, the worker uses reported cgroup usage.

| Estimated headroom at 512 MiB | Worker response |
| --- | --- |
| 20% or less, about 102 MiB free | Try reclaim and reduce admission if pressure persists |
| 5% or less, about 26 MiB free | Admit one small pass at a time above the emergency reserve |
| 8 MiB or less | Pause new passes and keep leases renewing |

Two trusted readings above 16 MiB reopen serial admission in this example. Headroom above 10%
allows the normal target to recover. Event 2010 reports admission restrictions and event 2011
reports reclaim time, managed memory, and headroom before and after collection.
[Worker memory qualification](performance-and-scaling.md#qualify-worker-memory)

When the directory supports `IResumableTenantDirectory`, Portia keeps one cursor across watch
reconnects; its offset is in-process state and is not a durable restart checkpoint. Ordinary
removal shares one `MultiTenantRunnerOptions.TenantStopTimeout` deadline between awaiting the
cancelled workload and its stop callback. Host shutdown retains its separate shared
`ShutdownGrace` budget.

Projectors implement `IProjectorHandler<TEvent>` or `IBatchProjectorHandler<TEvent>` and depend on
an application port. Its scoped adapter implements that port and `IProjectionStore` to load
progress and open an atomic unit of work. There is no repository
lookup through projector context. The repository owns queries and updates; a read model is the
simple data contract those queries return. Handlers receive `IProjectorContext<TEvent>` and
return `ValueTask<Result>`. The same result contract applies to reactors, with
`IReactorContext<TEvent>`. Return failures to Portia so the hosted worker can classify them and
apply its bounded retry policy.

Reactors implement `IReactorHandler<TEvent>` and register with `AddReactor<T>(name, pattern)`.
Their checkpoint store is host configuration; Portia does not require a separate registration in
the reactor class.
Cross-aggregate reads are allowed as advisory validation. Successful checks still require
[authoritative outcome validation](validation-authority.md) through the owning participants;
failed validation needs rejection, compensation, or explicit intervention.

Register `ITenantDirectory` when any workload is per tenant. Registration and infrastructure
setup can occur in either order, before building the host. `FixedTenantDirectory` serves a
membership fixed at startup, for a single-tenant or configured-tenant deployment. A deployment whose
tenants change at runtime names its lifecycle events once, and Portia reads them through the
registered event reader, wakes on the registered notifier, and resumes from a Fitz KV snapshot when
one is selected:

```csharp
services.AddSingleton<ITenantDirectory>(new FixedTenantDirectory(new TenantId("demo")));

// Or, read from the application's own tenant lifecycle events:
services.AddPortia()
    .AddEventSourcedTenantDirectory<TenantRegistered, TenantDeregistered>(
        EventStreamPattern.ForPattern("global", "tenants", "registry"),
        ev => new TenantId(((ITenantLifecycleEvent)ev).TenantId))
    .AddFitz(configuration.GetSection("Fitz"), fitz => fitz.UseKvTenantSnapshots("kv://global/tenants/snapshots"));
```

A directory the application registers itself is kept. Without a snapshot store the event-sourced
directory replays its lifecycle history on every start, which is correct but slow for a long
history; see [performance and scaling](performance-and-scaling.md#runtime-scaling-model).

Scoped repositories and dependencies can inject infrastructure-neutral `WorkloadContext` for
the current `Identity` and `Tenant`. Fitz holds and renews the workload's shard lease around the
complete projector or reactor run and cancels the shard's runs if the lease is lost.
`FleetRunOptions.PartitionStopTimeout` defaults to 30 seconds;
if work ignores cancellation beyond it after a release, a stop, or a lost lease, Portia faults the
runner and stops a hosted application instead of starting replacement work beside stale work. The
projectors of a stopping shard can use up to twelve seconds of it for their last saves, so keep it well
above that. The limit covers work only. A release that the broker has not confirmed leaves the lease to expire. Checkpoints use workload name, canonical event pattern,
and optional rebuild ID, keeping tenants and rebuild generations independent.
Reactions retain their system principal and causal event context. External reaction
effects remain at-least-once.

## Lifetimes and overrides

`AddFitz(...)` owns its long-lived clients: one for the application, and a second one for fleet
coordination or event writes. [Connections](fitz.md#connections) Host startup awaits connection
with a bounded timeout before listeners start. The connection for event writes opens in the background
after the first write. Worker scopes and RPC registrations are released on shutdown; host disposal releases the owned
connections.

`AddFitz(existingClient, configure)` accepts an already connected client and
neither connects nor disposes it. This allows an application to own the connection
explicitly. Conflicting connection configurations are rejected.

Default serializers use `TryAdd`; normal DI registrations can supply overrides.
Request envelope serializers used by transport consumers must support singleton
use. Actor validation and request execution happen inside per-delivery scopes.
`QueueRunner` and `RequestNotificationRunner` each accept one delivery-scope factory and create
and asynchronously dispose exactly one scope per delivery. Hosting installs the scoped factories. A queue runner additionally creates and disposes one
preflight scope before it enumerates its consumer; custom queue scope factories must provide an
`IQueuedRequestTerminalHandler` in each delivery scope where terminal failure reporting is wanted;
the observer is optional in both preflight and delivery scopes.

Duplicate component hosting is rejected before connection. Arbitrary custom transport listeners
remain explicitly application-owned and cannot be inferred or deduplicated by the shared builder.

See [projectors and reactors](projectors-and-reactors.md) for handler contracts and
EF Core, ADO.NET, and DynamoDB implementation considerations.

See [OpenAPI descriptions](openapi-descriptions.md) for typed member/schema text, response
descriptions, and optional document coverage validation.
