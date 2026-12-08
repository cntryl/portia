# Application project structure

A reviewer should be able to tell what a file owns from its folder and name, and review an
operation without following a chain of helpers. The same predictable layout lets an agent find
the right place for a change without inventing another convention. Keep rules explicit and the
resulting code easy for people to reason about.

These are application conventions. Portia's framework packages have their own public namespace
and package contracts. Enforce mechanically decidable application rules with analyzers, and
review business meaning and ownership. Do not add repository structure tests or weaken existing
diagnostics to accommodate a violation.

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
    Values/
    {Feature}PortiaExtensions.cs

Core/Execution/
    # shared request guards and pipeline behaviors
```

Use the established nested role folders shown above and shared Core areas described below. Keep
feature folders flat within each role and use the same feature names in Common and Core. If a concept
fits nowhere, reconsider the concept or amend the rule explicitly. There is one registration file
per Core feature, rather than one per component.

Place child entity classes and record classes in `Core/Features/{Feature}/Aggregates/Entities/`.
An entity represents a child with its own identity and lifecycle. Several aggregate types can reuse
the same entity type. Each root enforces the rules for the state it commits on its own stream.
The application chooses the representation of each child’s identity. Aggregate roots belong directly in `Aggregates/`.

Declare one top-level type per file, including enums and delegates. Nested types stay with their owner. Match the filename to the type; generic filenames use `OfT` for one parameter and `OfT2` for two, for example `Page<T>` in `PageOfT.cs`. A type already ending in the appropriate suffix does not repeat it. Partial declarations may use an aspect name such as `PageOfT.Serialization.cs`. Namespaces are the project's
`RootNamespace` followed by its folders, including in test projects. Api and Worker can use the
ordinary top-level `Program.cs` composition root.

| Core folder | Responsibility |
| --- | --- |
| Aggregates | Aggregate roots and directly owned rule or state collaborators. Keep together the decisions that must commit atomically. Child entities with their own identity and lifecycle live in `Aggregates/Entities/`. |
| Handlers | One handler per command or query; keep unrelated types elsewhere. |
| Reactors | Map committed facts to commands and send them. Do not hydrate aggregates or re-verify the source fact. |
| Projectors | Write read models through repositories. |
| Repositories | Own the feature's projection writes and queries; reads follow handler → repository → store. Queries never hydrate aggregates. |
| Authorization | Authorizers that read state or apply a real rule. A check every command shares belongs in registration rather than another file. |
| Ports | Interfaces to dependencies outside the feature, with a production implementation and a test that need them. |
| Values | Feature-owned values that are part of Core behavior. |
| Execution | Shared guards and pipeline behaviors used across features. Feature-specific components stay in their feature role folders. |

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

Composition is the way to keep a large aggregate reviewable. Aggregate collaborators must be directly referenced by an aggregate in the feature. Models have data-only shapes, values have immutable value shapes, and repository implementations satisfy a persistence contract or an interface declared in the feature. Concept budgets and helper-chain quality remain review responsibilities.

Static rules helpers and error factories belong inside the type that owns their business rule:
use private methods or nested types in the aggregate for aggregate invariants, or in the handler
for operation-specific orchestration. A separate aggregate collaborator is appropriate when the
aggregate directly uses it. Core enums follow that ownership too; reusable contract enums belong
in the Common feature's `Models/` folder. Common `Values/` holds immutable record values, not enums.
There is no general-purpose static-helper or global error-catalog role folder.

Contracts need no JSON context: Portia generates their metadata. A `JsonSerializerContext` an application keeps
for its own options belongs either at the project root with the project's root namespace, for example
`Shop.Common/ContractsJsonContext.cs`, or in a feature's `Serialization/` folder, for example
`Shop.Common/Features/Orders/Serialization/OrdersJsonContext.cs`. `Serialization/` holds only such contexts, and
the root slot is not a general exception for root-level helpers.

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
explicit positive schema version:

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

Set a role explicitly in `.editorconfig`:

```ini
[src/Shop.Mcp/**.cs]
portia_project_role = Mcp

[src/Shared.Hosting/**.cs]
portia_project_role = Host
```

`PortiaProjectRole` in `Directory.Build.props` is a build-time override:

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
any other name containing `.Core.`, such as `Shop.Core.Billing`, is a Core layer. Use `portia_project_role` or
`PortiaProjectRole` for other names. Test projects set `IsTestProject=true` or end in `.Tests` or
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
| PORTIA209 | Common declares executable members, except construction of sealed record values in Values. | Move other behavior into Core. |
| PORTIA210 | A request/event lacks a valid feature discriminator or explicit positive version. | Make an omitted default version explicit; never guess or change a wire identity. |
| PORTIA211 | A command handler's implementation consists solely of throwing `NotImplementedException`. | Implement the operation or remove its surface. |
| PORTIA212 | A query handler or reactor reaches Portia aggregate hydration/execution APIs through statically bound calls in the same compilation. | Use a read model in queries and dispatch commands from reactors. Command handlers may hydrate other aggregates for advisory checks. Choreography uses committed participant outcomes to resolve cross-aggregate requirements. |
| PORTIA213 | A production application project has an unsupported role. | Use Common, Core, Adapter, Api, Worker, Mcp, Host, or Shared. Set `portia_project_role` in `.editorconfig` or `PortiaProjectRole` in MSBuild. |
| PORTIA214 | A handler for an internal system request is never registered. | Register it in the owning feature with `AddRequestHandler`. |
| PORTIA215 | A host (never an adapter) references a Core project with `Hosting/*HostingExtensions` but neither calls one nor calls a referenced Shared composition method that composes the layer. | Compose the layer directly or through the application root; otherwise remove the reference. |
| PORTIA216 | A feature folder is declared in two Core projects with the same root namespace. | Keep each feature in one Core project. |
| PORTIA217 | An adapter directly binds an application port or creates a checkpoint identity in its hosting extension. | Register the concrete implementation in the adapter and move the port binding or identity creation to shared Host setup. |

Namespaces follow folders, so a feature named after a reserved word of another .NET language, such
as `Shared`, would trip CA1716. Portia suppresses CA1716 for a feature segment, as in
`Shop.Core.Features.Shared.Values`; the diagnostic stays when the reserved word is anywhere else.

Constructors for sealed Common value records may validate, normalize, and initialize state. An analyzer cannot prove that arbitrary constructor callees are pure; known infrastructure dependencies remain subject to dependency diagnostics.

That construction exemption is limited to `Values/`. Executable constructors in `Commands/` or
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
