# Application project structure

A reviewer should be able to tell what a file owns from its folder and name, and review an
operation without following a chain of helpers. The same predictable layout lets an agent find
the right place for a change without inventing another convention. Keep rules explicit and the
resulting code easy for people to reason about.

These are application conventions. Portia's framework packages have their own public namespace
and package contracts. Use analyzers for mechanically decidable application rules. Review business meaning and ownership
using the decisions each type makes and the source of their authority.

## Projects and dependencies

Place application projects in `src/` and their test projects in `test/`, with the solution at the
application root. The [Accounts solution](../example/Account.slnx) uses this layout.

| Project | Owns |
| --- | --- |
| `{App}.Common` | Commands, queries, events, models, and shared values grouped by feature; data contracts without executable behavior. It may depend on contract-only `{App}.*.Abstractions` projects. |
| `{App}.Core` | Aggregates, handlers, reactors, projectors, repositories, and their feature registration. Its application project dependencies are Common and any `{App}.*.Abstractions` projects. |
| `{App}.Core.{Layer}` | Optional Core layer for a large application: more features, with the same layout and root namespace as Core. A layer may also reference the Core projects below it. |
| `{App}.Adapters.{Provider}` | Provider implementations of Core's repository ports and their SQL and schema helpers, under `Features/{Feature}/Repositories/`. An adapter references Common, Core and its layers, `*.Abstractions` projects, and provider packages. Its `Hosting/*HostingExtensions.cs` methods register provider-local services and repository implementations. It never references a Host, Api, Worker, Mcp, Shared, or another adapter. |
| `{App}.Host.Api` | HTTP routes, transport mapping, authentication, and API composition. |
| `{App}.Host.Worker` | Background hosting and worker composition for registered Core operations. |
| `{App}.Host.Mcp` | MCP transport, tool or resource declarations, and MCP composition. |
| `{App}.Host` | Shared host composition that chooses application read and write port bindings independently, creates checkpoint identities, and calls Core feature registrations. Omit it when the entry points can compose their dependencies directly. |
| `{App}.Shared` | Shared non-business library code used by multiple hosts or layers. |

Keep aggregates, request and event contracts, and Portia business components in Common or Core.
Entry points reference those projects and may share `{App}.Host`. They compose independently of
sibling entry points. Portia derives the application identity from the project name or assembly
name. `Shop.Host.Api` and `Shop.Api` both identify an API host for `Shop`. The same rule applies to
Worker and Mcp.

Keep storage selection and connection setup in composition, and put provider code in an
`{App}.Adapters.{Provider}` project that Host or an entry point references. Core and Common cannot
reference provider or host packages. A feature declares the read and
write operations it needs. Typed projector registration binds the store that commits those writes
and the checkpoint together. Cassie repositories can use `CassieProjectionStore` for that
transaction and standard ADO.NET commands for their SQL. A feature can supply an adapter for
another datastore without changing its handlers.

Adapter repository folders can hold plain provider helpers alongside port implementations,
including helpers that use an adapter-local interface. Put the service registration in the
adapter's static `Hosting/*HostingExtensions.cs` class. Core owns Portia business registrations.
Host selects application port bindings and can pass a checkpoint identity to a provider
registration that needs it.

A large application can split Core into layers, such as `Shop.Core` and `Shop.Core.Billing`. Each
layer owns whole features, keeps the Core layout and root namespace, and exposes a static
`{Layer}HostingExtensions` class in its root `Hosting/` folder. Every host references and calls the
layers it composes. Project references keep layers acyclic; which layers may reference each other
otherwise remains a review decision.

Organize test projects by the dependencies they need for unit, integration, and functional tests.
Mirror the application's feature folders within each suite. Use `Should<Outcome>Given<State>[When<Action>]`
names and Arrange, Act, Assert phases. See the [testing pyramid](testing.md#the-testing-pyramid).

## Features and files

```text
Common/Features/{Feature}/
    Commands/
    Queries/
    Events/
    Models/
    Values/
    Serialization/

Core/Features/{Feature}/
    Aggregates/
        Entities/
    Handlers/
    Reactors/
    Projectors/
    Repositories/
    Authorization/
    Ports/
    Models/
    Values/
    Rules/
    Execution/
    Settings/
    Serialization/
    {Feature}PortiaExtensions.cs

Core/Execution/
    # shared request guards and pipeline behaviors
```

Use the established nested role folders shown above and shared Core areas described below. Use business area subfolders within a role when they make a feature easier to navigate.
Use the same feature names in Common and Core. If a concept
fits nowhere, reconsider the concept or amend the rule explicitly. There is one registration file
per Core feature, rather than one per component.

Place child entity classes and record classes in `Core/Features/{Feature}/Aggregates/Entities/`.
An entity represents a child with its own identity and lifecycle. Several aggregate types can reuse
the same entity type. Each root enforces the rules for the state it commits on its own stream.
The application chooses the representation of each child’s identity. Aggregate roots belong in `Aggregates/` or a business area within it.

Declare one top-level type per file, including enums and delegates. Nested types stay with their owner. Match the filename to the type; generic filenames use `OfT` for one parameter and `OfT2` for two, for example `Page<T>` in `PageOfT.cs`. A type already ending in the appropriate suffix does not repeat it. Partial declarations may use an aspect name such as `PageOfT.Serialization.cs`. Namespaces are the project's
`RootNamespace` followed by its folders, including in test projects. Api and Worker can use the
ordinary top-level `Program.cs` composition root.

| Core folder | Responsibility |
| --- | --- |
| Aggregates | Aggregate roots and the rule or state collaborators they reach within this folder. Keep together the decisions that must commit atomically. Child entities with their own identity and lifecycle live in `Aggregates/Entities/`. |
| Handlers | One handler per command or query; keep unrelated types elsewhere. |
| Reactors | React to committed facts through commands or gateways. Use commands when a reaction requires a new aggregate decision. |
| Projectors | Write read models through repositories. |
| Repositories | Own the feature's projection writes and queries; reads follow handler → repository → store. Queries never hydrate aggregates. |
| Authorization | Request authorizers and application policies that own access decisions. |
| Ports | Interfaces to dependencies outside the feature, with a production implementation and a test that need them. |
| Models | Data-only models owned by the feature, including projected rows shared by repositories and processors. |
| Values | Immutable domain values whose meaning and equality come from their contents, such as a date range or monetary amount. |
| Rules | Business rules and their supporting types shared by multiple participants in the feature. |
| Settings | Feature configuration classes, including defaults and local validation. Host may bind the settings without changing where their types are declared. |
| Serialization | Application codecs, JSON contexts, converters, converter factories, and shared serializer options. |
| Execution | Request guards, pipeline behaviors, and execution coordination. |

### Choose a home for records and helpers

Trace the production callers. Name what the type represents, what decision it makes, and which
change would make it evolve. A record's immutability and a helper's method count give the reviewer
less evidence than its role in that path.

| What changes with this type? | Where it belongs |
| --- | --- |
| The meaning, equality, or validity of a domain datum, such as a billing period. | `Values/` in the feature that owns the meaning. Compose the value into requests, events, or models that use it. |
| The fields a query returns or a projection stores. | `Common/Features/{Feature}/Models/` for caller-facing data, or Core `Models/` for provider-neutral projection rows. Keep storage shapes private to one provider in that adapter's repositories. |
| The rule one aggregate enforces or a business policy several participants use. | Keep the first with its aggregate. Put the shared pure policy in the feature's `Rules/` and let each participant enforce its own decision. |
| How an authorized operation sequences work, preflights surrounding state, or handles a request pipeline step. | Use the command's handler for its own execution. Use `Execution/` for a named coordination responsibility, guard, or pipeline behavior. Use a reactor when a committed fact initiates the workflow step. |

A projected balance row and its source positions belong in Models because they change with the
projection. An authorized availability check can be a guard. A formula that would give the same
answer without a request context or surrounding I/O is a candidate for the rule's owner. For a
helper that mixes responsibilities, trace the policy, reads, and committed outcome before moving
it. Preserve authorization and decision ownership when separating them.
[Accounts projection row](../example/src/Acme.Accounts.Core/Features/Accounts/Models/AccountProjectionEntry.cs) ·
[Account tenant guard](../example/src/Acme.Accounts.Core/Features/Accounts/Execution/AccountTenantGuard.cs)

### Place dependencies by what they do

`PORTIA203` reports code under `Features/{Feature}/Sources/`. To place an existing source type,
start with its caller and the evidence it returns. For an external dependency, declare the
operation the feature needs in `Ports/`, name it for that operation, and wire its implementation
in the host. For a projected query, put the read behind the feature's repository. Put logic private
to a handler or aggregate with that type.
Use the aggregate that owns a rule to make its write decision. Treat another aggregate's state or
a projected read as advisory evidence when checking a cross-aggregate assumption.

For example, Accounts defines its stream address on `Account` and uses Portia's aggregate reader
to inspect the single opening fact. The balance lookup uses the projection repository and the
withdrawal handler asks that repository for freshness. [Accounts ledger](getting-started.md#2-follow-one-deposit-through-the-application)

### Organize aggregate behavior

When reviewing a consumer of event history, look at what it does with successive events.
Hydration restores the owning aggregate and its child entities. A projector builds a read
model and commits its progress with that model. A handler that folds those same facts to
reconstruct the owner's state can arrive at a different decision as the owner changes.
Use the owning aggregate for its decision and a projector for derived state. Inspecting
one fact to verify a projection snapshot, or mapping committed facts to change notifications,
does not reconstruct the owner's state. For a cross-aggregate workflow, the participant's
committed outcome governs completion. [Validation authority](validation-authority.md)

Start aggregate sizing decisions with the invariants and their owners. Extract an entity when it has
its own identity and lifecycle and participates in an atomic rule with its root. Entity methods may
propose facts about the entity's own lifecycle; the root decides whether those facts fit
aggregate-wide invariants and emits them on the root stream. Replay handlers rebuild both root and
child state from those facts. Multiple aggregate types can raise the same event type. Each occurrence
belongs to the stream on which its root raised it.

Keep private rule and state collaborators with the aggregate. The analyzer follows references from roots
through collaborators and entities within the feature's `Aggregates/` tree. Put a business rule used by
more than one participant in the feature's `Rules/` folder. A billing schedule calculation can live
there when an aggregate uses it to price a bill and a handler uses it to quote a payment.
The aggregate still owns the decision it commits. Referencing the calculation does not establish
ownership of the other participant's decision.

Keep configuration in `Settings/` with the feature that defines its meaning and defaults. Use ordinary
options classes. The folder declares their purpose, including when a separate host binds them.

Portia generates contract metadata. Put an application-owned `JsonSerializerContext` at the project
root with the project's root namespace or in its feature's `Serialization/` folder.
Keep custom converters and shared options alongside the contracts or application data they serialize. An options
holder exposes serializer options or contexts through static fields or properties and can use
private helpers to construct them. Common allows serialization implementation in that role and checks
contracts for executable business behavior.

In Core, `Authorization/` and `Serialization/` declare the responsibility of an ordinary application
type. For example, a policy shared by authorizers and readers belongs in `Authorization/`, and a
codec shared by command and query handlers belongs in `Serialization/`. An ordinary policy or codec
needs only the interfaces its callers use. Portia components such as request handlers still belong
in their assigned role folders.

A repository does not always need a feature-local interface: an implementation that satisfies an
existing persistence contract, such as `IProjectionStore`, `IProjectionCheckpointStore`, or
`CassieProjectionStore`, is accepted directly. For an
application-specific repository, a feature-local interface describes the feature's read/write
boundary. Registering and calling a concrete helper alone does not establish that it is a repository;
do not add an empty interface merely to silence PORTIA204.

## Contracts and business behavior

Commands name business actions and queries name requested information. Avoid module prefixes,
plural resource names, and numeric suffixes. Events name completed business facts in PascalCase.
Requests and events declare two snake_case discriminator parts, `{feature}.{name}`, and an
explicit positive schema version. Preserve the wire identity when a feature changes its source folder:

```csharp
[Discriminator("order_lines.place_order", 1)]
public sealed record PlaceOrder(Uuid OrderId) : IRequest;
```

Commands return no content, a receipt, or commit facts and values produced directly by the write.
They do not return read models. Events carry business facts, leaving metadata and stream identity
to Portia. Remove superseded contracts, routes, projectors, and tests together before release;
do not introduce compatibility shims for an unreleased design.

Local aggregate validation is authoritative within that aggregate's atomic consistency boundary.
Cross-aggregate reads can reject predictable failures early, but remain advisory. Choreography
must consume the owner's authoritative acceptance or rejection facts before completing an
operation, with explicit rejection, compensation, or intervention when an assumption fails.
Pending and unknown outcomes remain visible until resolved. See [validation authority](validation-authority.md)
for the race, replay, idempotency, and failure-resolution requirements.

Introduce a concept only when a production implementation and a test need it. Keep a command
reviewable in a handful of files; explain why more than roughly six are necessary. Do not ship
command handlers that only throw `NotImplementedException`. Any deliberate query API stubs must
be identified in one application-owned place.

Documentation lives under `docs/`. Keep one living document per aggregate describing its
invariants, identity, and concurrency decisions in prose. Remove raw AI review output, judgment
JSON, superseded designs, and other generated residue; Git retains history.

## Analyzer setup

Set `PortiaProjectRole` in a project file or a scoped `Directory.Build.props` when the project
name does not identify its role.

```xml
<PropertyGroup>
  <PortiaProjectRole>Shared</PortiaProjectRole>
</PropertyGroup>
```

The application diagnostics below ship in `Cntryl.Portia.Analyzers`. Reference that package in application and test projects, and
enable the convention once in the application's shared `Directory.Build.props`:

```xml
<PropertyGroup>
  <PortiaProjectStructure>true</PortiaProjectStructure>
</PropertyGroup>
```

The package exports the project directory, project name, root namespace, and `IsTestProject` to
Roslyn. It recognizes `.Common`, `.Core`, `.Host`, `.Shared`, and the entry-point suffixes
`.Host.Api`, `.Host.Worker`, and `.Host.Mcp` (also `.Api`, `.Worker`, and `.Mcp`);
a name containing `.Adapters.` followed by a provider, such as `Shop.Adapters.Cassie`, is an adapter;
any other name containing `.Core.`, such as `Shop.Core.Billing`, is a Core layer. The project can
also supply `portia_project_role` in a global analyzer config. An MSBuild role takes precedence. Test projects set `IsTestProject=true` or end in `.Tests` or
`.Testing`; filename and namespace checks still apply to them, while application role, dependency,
and business-component checks do not. Generated source is excluded. Folder
checks skip linked source outside the project because Roslyn does not expose its logical Link
path; they do not scan the filesystem or invent a folder.

The diagnostics are enabled warnings in the `PortiaStructure` category. To stage adoption using [Roslyn severity configuration](https://learn.microsoft.com/en-us/dotnet/fundamentals/code-analysis/configuration-options):

```editorconfig
dotnet_analyzer_diagnostic.category-PortiaStructure.severity = none
dotnet_diagnostic.PORTIA211.severity = warning
dotnet_diagnostic.PORTIA212.severity = warning
```

The diagnostics are enabled warnings by default. `TreatWarningsAsErrors` makes them build failures. Normal
Roslyn severity configuration and deliberate suppressions apply. Existing Portia diagnostics
retain their behavior regardless of this opt-in.

| Diagnostic | Checks | Code fix |
| --- | --- | --- |
| PORTIA200 | Multiple declared types in a file. | Move a top-level type into its own named file. |
| PORTIA201 | A filename differs from its type's name, including `OfT` for generics. | Rename the file, retaining the type's name. |
| PORTIA202 | A namespace differs from RootNamespace plus folders. | Change the document namespace and update references across the solution. |
| PORTIA203 | Common/Core/Adapter files fall outside the closed feature folders (adapters allow only `Repositories`), including files in a feature's `Sources/` folder. | Diagnostic explains the allowed folders or how to place the code by responsibility. |
| PORTIA204 | A known component role is in the wrong folder, or a port is not an interface. It also rejects authored aggregates, request/event contracts, projectors, reactors, bootstrap handlers, and recognized Portia business components declared in Api, Worker, Mcp, Host, or Shared; `Aggregates/Entities/` holds child entity classes and record classes. | Diagnostic identifies the misplaced type and the folder's role. |
| PORTIA205 | One handler implements contracts for multiple requests. | Separate the operations deliberately. |
| PORTIA206 | Common references an application project other than a `*.Abstractions` project, or Core references one other than Common, another Core project, or a `*.Abstractions` project; either references a provider or host package (Fitz, Cassie, Mcp, Jwt, OpenTelemetry, ASP.NET Core, storage, communications, data protection, secrets, or Testing). An Adapter references a Host, Api, Worker, Mcp, Shared, or another Adapter of its application. Api, Worker, and Mcp reference each other, or Shared references one of them. | Move provider code into an `{App}.Adapters.{Provider}` project and composition into Host or an entry point. |
| PORTIA207 | Core component registration occurs outside its feature registration file, or an Adapter registers a component. | Diagnostic names the destination file. |
| PORTIA209 | Common declares executable members. Sealed value construction, private validation, event catalog adapters, and serialization implementation have scoped exemptions. | Move other behavior into Core. |
| PORTIA210 | A request/event lacks two snake_case wire name parts or an explicit positive version. | Make an omitted default version explicit; never guess or change a wire identity. |
| PORTIA211 | A command handler's implementation consists solely of throwing `NotImplementedException`. | Implement the operation or remove its surface. |
| PORTIA212 | A query handler or reactor reaches Portia aggregate hydration/execution APIs through statically bound calls in the same compilation. | Use a read model for query data. When a reactor needs an aggregate decision, send a command to its owner. Command handlers may hydrate other aggregates for advisory checks. Choreography uses committed participant outcomes to resolve cross-aggregate requirements. |
| PORTIA213 | A production application project has an unsupported role. | Use Common, Core, Adapter, Api, Worker, Mcp, Host, or Shared. Set `PortiaProjectRole` in MSBuild or `portia_project_role` in a global analyzer config. |
| PORTIA214 | A handler for an internal system request is never registered. | Register it in the owning feature with `AddRequestHandler`. |
| PORTIA215 | A host (never an adapter) references a Core project with `Hosting/*HostingExtensions` but neither calls one nor calls a referenced Shared composition method that composes the layer. | Compose the layer directly or through the application root; otherwise remove the reference. |
| PORTIA216 | A feature folder is declared in two Core projects with the same root namespace. | Keep each feature in one Core project. |
| PORTIA217 | An adapter directly binds an application port or creates a checkpoint identity in its hosting extension. | Register the concrete implementation in the adapter and move the port binding or identity creation to shared Host setup. |

### Command and stream boundaries

A command execution can save one aggregate at most once. That save can append several events,
and each committed event can feed multiple reactors and projectors. A decision with no pending
events can complete without an append, as on an exact retry. Separate branches or switch arms can
each contain a save when a single execution can reach only one of them.

Core projects can opt in separately by setting `PortiaCommandBoundaries` to `true` along with
`PortiaProjectStructure`. `PORTIA218` and `PORTIA223` are errors when enabled. The other rules
default to warnings. Each diagnostic supports individual Roslyn severity configuration.

| Diagnostic | Checks | Use instead |
| --- | --- | --- |
| PORTIA218 | One supported path through a unary command handler requests two saves, including to the same aggregate. Both call sites are included. | Record all events for one owner's decision in a single save. Use a reactor to ask any additional owner for an authoritative outcome. |
| PORTIA219 | Code in one Core feature directly requests a commit on an aggregate owned by a different feature. | Dispatch the owning command at the entry point, or let a reactor dispatch it after the first owner's commit. Keep advisory reads through `IAggregateReader`. |
| PORTIA220 | A Core feature calls the raw append API, or a unary request handler directly or through a statically resolved helper opens a raw event replay. | Use an aggregate to write, or a read model for ordinary query data. |
| PORTIA221 | A unary command handler dispatches another command through the request bus, directly or through a statically resolved source helper. | Commit the first owner's fact and let a reactor dispatch the next command. A handler that only forwards a command can route the entry point to the owning command. |
| PORTIA222 | Core feature code awaits a command dispatch or aggregate execution and ignores its result. | Return the outcome, handle failure, or pass it to the code responsible for resolving it. |
| PORTIA223 | A loop in a unary command handler can return to an aggregate save. | Save once or fan out typed owner commands from a reactor or through a queue. |
| PORTIA224 | A command path can save twice when at least one save depends on `CommitOnSuccess`. The warning includes both calls. | Keep one owner's changes together. Have a reactor request the next owner's decision. |
| PORTIA225 | A loop can return to a `CommitOnSuccess` call after it succeeds. | Give independent operations their own commands and stable identities. |

For example, a handler that awaits `ExecuteAsync(order, o => AggregateOutcome.Commit(o.Place()), …)`
and then unconditionally awaits a separate `ExecuteAsync(stock, s => AggregateOutcome.Commit(s.Reserve()), …)`
requests two commits. The order can commit its intent and remain pending until Inventory's owner commits
acceptance or refusal. An early stock read can still inform preflight. [Validation authority](validation-authority.md)

The checks count save requests even when there are no pending events. They treat `SaveAsync`,
`Commit` and a visibly successful `CommitOnSuccess` as definite requests. They skip `Discard` and
`CommitOnSuccess` with an explicit failure. When an aggregate method supplies the result,
`CommitOnSuccess` usually depends on a decision made at runtime. The analyzer reports one
pair and one repeatable save at most per handler. A definite pair takes precedence over a
conditional pair, and the same priority applies to loops.

```csharp
// PORTIA224 points to both calls. Reaching the second means the first succeeded.
var placed = await executor.ExecuteAsync(order, o => AggregateOutcome.CommitOnSuccess(o.Place()), context, ct);
if (!placed.IsSuccess)
    return placed;

return await executor.ExecuteAsync(stock, s => AggregateOutcome.CommitOnSuccess(s.Reserve()), context, ct);
```

If the second decision refuses, the caller sees that failure and the first owner's committed
events remain available for replay. Keep the order pending until Inventory records acceptance
or refusal. On replay, use the same reservation identity to recover that outcome.

The reverse guard, `if (placed.IsSuccess) return placed;`, reaches a fallback only after
`CommitOnSuccess` discarded the first decision. That path stays quiet. A loop that exits on success
can likewise retry after a discard. A plain `Commit` can persist a refusal, so the same guard
cannot rule out a second save there.

The save checks follow statically resolved, straight-line source helpers. They recognize a direct
`IsSuccess` check or its negation on the awaited result or a local just assigned that result,
including through a helper that returns it unchanged. More complex guards can produce warnings.
The loop checks cover `foreach`, `while`, `do`, and `for` without a condition. A loop that always
returns or breaks at its save cannot repeat that call site. Review opaque callbacks, correlated
conditions, exception regions, counted `for` loops and unresolved calls separately. The ownership
check also recognizes conditional commits. Exact record lookups, tail cursors, read capability
declarations, and raw reads reached only from streaming handlers are outside the raw replay check.

To adopt the conditional checks in a project that treats warnings as errors, start with
suggestions in `.editorconfig`. Review the findings, then change each severity to `error` when
ready. For a reviewed exception, document why only one save can commit and scope a
`#pragma warning disable` and `restore` to the handler declaration for `PORTIA224` or the loop's
save call for `PORTIA225`.

```ini
[*.cs]
dotnet_diagnostic.PORTIA224.severity = suggestion
dotnet_diagnostic.PORTIA225.severity = suggestion
```

`PORTIA221` also reports a handler that only forwards a command. It covers `SendAsync` and
`DispatchAsync` when the dispatched request has a concrete static type. A read-only request or
queue publication is allowed. Dispatches whose request type is hidden behind an interface, an
open generic type, a delegate, or an unresolved call remain for review.

```csharp
// PORTIA221 in a command handler after the order has committed.
return await requests.SendAsync(new ReserveStock(orderId, reservationId), context, ct);
```

```csharp
// In the reactor for OrderPlacementRequested. Inventory records acceptance or refusal.
var reservationId = context.CreateEffectId("reserve-stock");
return await requests.SendAsync(new ReserveStock(context.Trigger.OrderId, reservationId), context, ct);
```

The order stays pending until it consumes Inventory's recorded outcome. If the inventory command
fails to record an outcome, the reactor reports the failure and processing stays incomplete.

`PORTIA222` recognizes a bare `await`, an explicit discard, and a local result with no reads in
its scope. It checks direct awaits, including `ConfigureAwait`, and leaves results returned or
passed on to the receiving code. Review whether the receiving code handles failure and whether
overwrites can hide an outcome. `SaveAsync` reports failure by throwing and returns no result value.
For an intentional best-effort call, use a scoped suppression and document the reason beside it.

```csharp
// PORTIA222 because the caller would always see success.
_ = await executor.ExecuteAsync(order, o => AggregateOutcome.Commit(o.Place()), context, ct);
return Result.Success;
```

```csharp
// The caller receives the aggregate execution's outcome.
return await executor.ExecuteAsync(order, o => AggregateOutcome.Commit(o.Place()), context, ct);
```

Scheduled commands have the same write boundaries. A reconciliation handler can discover due work
with advisory reads and enqueue a bounded page of typed owner commands. For example, saving each
order line from a `foreach` can hit `PORTIA223`. Enqueue one `CancelOrderLine` command per line and
let each owner save its own decision once.
[Scheduled fan-out recipe](agent-recipes.md#fan-out-scheduled-commands)

Namespaces follow folders, so a feature named after a reserved word of another .NET language, such
as `Shared`, would trip CA1716. Portia suppresses CA1716 for a feature segment, as in
`Shop.Core.Features.Shared.Values`; the diagnostic stays when the reserved word is anywhere else.

Constructors for sealed Common value records may validate, normalize, and initialize state. An analyzer cannot prove that arbitrary constructor callees are pure; known infrastructure dependencies remain subject to dependency diagnostics.

That construction exemption applies at any depth within `Values/`. Executable constructors in `Commands/` or
`Models/` remain subject to PORTIA209. For contract input requiring normalization or validation,
represent the validated datum as a sealed record value in `Values/` and compose it into the command
or model, or perform operation-specific validation in Core. A total warning count alone does not
establish which construction patterns were reported.

Code actions name the exact change and use the IDE's normal preview. File actions decline existing
destination files or directories and linked files. Splitting moves nested types with their owner and declines
file-local types and conditional directives that require a semantic decision. File-leading
`#nullable` and `#pragma warning` directives are copied to each split file. Namespace changes use
[Roslyn's document namespace refactoring](https://source.dot.net/Microsoft.CodeAnalysis.Features/src/roslyn/src/Analyzers/Core/CodeFixes/MatchFolderAndNamespace/AbstractChangeNamespaceToMatchFolderCodeFixProvider.cs.html)
to update references, and decline known destination conflicts and partial types spread across files.
Fix All supports document, project, and solution scopes for these actions. File operations check
for collisions among solution documents and existing files or directories on disk.
In the tested .NET 10 MSBuild workspace, adding documents also adds explicit `Compile` items that
conflict with SDK default globs, while replacement renames did not take effect. PORTIA200 and
PORTIA201 file fixes are therefore unavailable in that workspace; apply them in an IDE that supports
safe file operations. PORTIA202 can still be applied by `dotnet format`.

Analyzer tests compile small application samples and exercise the diagnostics and code actions.
They are not repository structure tests. They do not establish business semantics, absence of
indirection, production implementations/tests for every port, or a complete cross-project graph.
Those remain review requirements, alongside authoritative outcome-validation behavior tests.
When a repeated violation is mechanically distinguishable, add an analyzer rather than another
convention test or an abstraction whose only purpose is to placate a check.

## Generated code

The same reviewability goal applies to the framework's generators. Generated source grows with
the number of components and contracts; it must not multiply a compilation-wide catalog by
the number of registration calls. Emit shared blocks once and initialize them once per builder
and producing assembly, with retry when initialization fails.

Design-time work filters syntax before binding symbols, keeps per-node models independent of
unrelated files, and compares models by value so unchanged output can be cached. Preserve
diagnostic locations, cancellation, invalid-code handling, and changes to referenced contracts.

Runtime dispatch uses typed calls and cached metadata. Remove avoidable repeated setup,
reflection, captured callbacks, and resizing buffers. Preserve handler order, failure propagation,
context ownership, and retained batch contents; allocation reduction never justifies reusing a
context or buffer that application code can still observe. Qualify changes with the compiler
campaign and the relevant runtime benchmarks, reporting source size, incremental generation,
startup, allocations, and dispatch costs separately. See [performance and scaling](performance-and-scaling.md).
