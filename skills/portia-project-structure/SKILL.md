---
name: portia-project-structure
description: Organize a Portia application and place types by ownership across Common, Core, adapters, hosts, features, roles, and test projects. Use when creating projects, moving files, fixing PORTIA200-220 diagnostics, or wiring feature registration.
license: Apache-2.0
---

# Structure a Portia application

Design the project, feature, folder, and file so the production owner of a rule is visible
without a chain of helpers. Use the [aggregate-design skill](../portia-aggregate-design/SKILL.md),
[command-design skill](../portia-command-design/SKILL.md), and
[projector-design skill](../portia-projector-design/SKILL.md) for behavior; use this skill for
where that behavior belongs and how projects may depend on each other.

## Completion criteria

The structure is complete when every changed type has one responsibility and owner, one production
project, a valid dependency path, and one feature-local registration or composition path.

## Choose the project roles

| Project | Owns |
| --- | --- |
| `{App}.Common` | Data-only commands, queries, events, models, and values grouped by feature. |
| `{App}.Core` | Aggregates, handlers, reactors, projectors, repositories, ports, and feature registration. |
| `{App}.Core.{Layer}` | Optional acyclic Core layer with the same feature layout and root namespace. |
| `{App}.Adapters.{Provider}` | Provider implementations of Core ports and provider-local hosting registration. |
| `{App}.Host` | Shared port bindings, checkpoint identities, and Core layer composition. |
| `{App}.Host.Api` | HTTP routes, authentication, and API composition. |
| `{App}.Host.Worker` | Worker composition and background hosting. |
| `{App}.Host.Mcp` | MCP tools, resources, prompts, and composition. |
| `{App}.Shared` | Non-business code shared by entry points or layers. |

Keep provider and host packages out of Common and Core. Entry points compose independently and
do not reference sibling entry points. Adapters never reference a host, shared project, or
another adapter.

Keep a feature in one Core project. A Core layer may own many features but must not split a
feature across layers. A host calls the Core feature or layer composition it references.

## Organize a feature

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
    # shared guards and pipeline behaviors
```

Use the same feature name in Common and Core. Use business subfolders inside a role when they
make navigation clearer. Keep one feature registration file rather than one registration file
per component.

| Folder | Responsibility |
| --- | --- |
| `Aggregates` | Aggregate roots and rule/state collaborators reached by that root. |
| `Aggregates/Entities` | Stable child entities with identity and lifecycle inside a root stream. |
| `Handlers` | One handler per command or query. |
| `Reactors` | React to committed facts through commands or replay-safe gateways. |
| `Projectors` | Derive read models and stage model/checkpoint progress. |
| `Repositories` | Feature projection writes and read ports; no aggregate hydration for queries. |
| `Authorization` | Request authorizers and application access policies. |
| `Ports` | Interfaces for dependencies outside the feature. |
| `Models` | Provider-neutral projected or feature-owned data. |
| `Values` | Immutable domain values with meaning or equality based on content. |
| `Rules` | Pure rules shared by multiple participants in the feature. |
| `Execution` | Guards, pipeline behaviors, and named workflow coordination. |
| `Settings` | Feature configuration and defaults. |
| `Serialization` | Application converters, contexts, and serializer options. |

## Choose a home by responsibility

Trace production callers and the change that would make a type evolve:

| Type | Place |
| --- | --- |
| Meaningful domain datum or validated value | Feature `Values/` |
| Caller-facing model or projected row | Common `Models/` or Core `Models/` |
| Pure rule used by several participants | Feature `Rules/` |
| Rule owned and committed by one aggregate | Aggregate folder or aggregate collaborator |
| Handler-specific sequencing or execution | `Handlers/` or feature `Execution/` |
| Guard or pipeline behavior | `Execution/` |
| Reactor workflow initiated by a committed fact | `Reactors/` |
| External provider operation | Core `Ports/`, adapter implementation, Host or entry-point composition |
| Provider SQL or storage helper | Adapter's feature repository or provider-local helper |
| HTTP, MCP, queue, or schedule transport | Entry adapter and composition |

Do not create an interface solely to silence a structure rule. Add a feature repository interface
when the application owns a read/write boundary. Existing persistence contracts such as
`IProjectionStore`, `IProjectionCheckpointStore`, or `CassieProjectionStore` can be implemented
directly by the adapter.

## Keep files and namespaces closed

Declare one top-level type per named file, matching the filename (`OfT`/`OfT2` for generics,
e.g., `PageOfT.cs`). Use `RootNamespace` plus the folder path for namespaces, including tests;
nested types stay with their owner. Common contracts are data-only (sealed value records may
validate/normalize in construction; serialization and event-catalog adapters have scoped
exemptions). Commands and models must not gain executable domain behavior.

## Respect composition boundaries

Common depends only on contract-only abstractions. Core depends on Common, another Core layer,
and application abstractions — never provider or host packages. Adapters implement Core ports
and contain provider code; they do not bind application ports or create checkpoint identities.
Shared Host setup wires concrete implementations and checkpoint identities; entry points compose
and expose them without implementing handlers or business decisions.

```csharp
public static class AccountsPortiaExtensions
{
    public static PortiaBuilder AddAccountsFeature(this PortiaBuilder builder, CheckpointIdentity checkpoint) =>
        builder.AddRequestGroup<AccountRequests>()
            .AddRequestAuthorizer<AccountRequestAuthorizer>()
            .AddProjector<AccountProjector, IAccountProjectionRepository>(checkpoint);
}
```

## Use analyzer diagnostics and code fixes

Enable `PortiaProjectStructure` for application conventions.

| Diagnostic | Meaning |
| --- | --- |
| `PORTIA200`/`201`/`202` | One type per file, matching filename, and folder-derived namespace. |
| `PORTIA203`/`204` | Closed feature folders and component role placement. |
| `PORTIA205` | One handler contract responsibility per handler. |
| `PORTIA206` | Project dependency boundaries. |
| `PORTIA207` | Core feature-local component registration. |
| `PORTIA209` | Common contract behavior restrictions. |
| `PORTIA210` | Two-part snake_case wire names and explicit positive versions. |
| `PORTIA211` | Unimplemented command handlers. |
| `PORTIA212` | Queries and reactors reach aggregate hydration through statically bound calls in the same compilation. A query uses a read model. A reactor sends the owning command when it needs a decision. |
| `PORTIA213`-`217` | Supported project roles, internal registration, Core-layer composition, feature ownership, and adapter composition. |

`PortiaCommandBoundaries` checks multiple saves on one path and repeated saves in loops.
Definite saves use `PORTIA218` and `PORTIA223`. Conditional saves use `PORTIA224` and `PORTIA225`.
`PORTIA219`–`PORTIA222` cover foreign commits, raw streams, nested dispatch and ignored results.
Advisory reads remain valid.
Review the [scope](../../docs/project-structure.md#command-and-stream-boundaries) before enabling errors.

Use code fixes only after reviewing ownership and cross-project references. Analyzer tests prove
structure mechanics, not business completeness. The review still must prove authorization,
atomicity, replay, provider behavior, and authoritative outcomes.

## Examples

Accounts puts aggregates in Core, requests and events in Common, and Fitz/Cassie providers in
adapters. Shared Host setup binds ports and checkpoint identity. The API routes and authenticates,
query handlers use read models through repository ports, and each feature registers its components once.

## Evidence to produce

- Confirm the project graph and feature ownership before and after a move.
- Run the enabled structure diagnostics and inspect all file/namespace/code-fix conflicts.
- Verify no provider package or sibling host crosses a prohibited dependency edge.
- Exercise the moved behavior through the public command/query entry point and its real test suite.
