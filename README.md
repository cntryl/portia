# Portia

Portia is a .NET 11 framework for business applications that need to enforce rules,
explain decisions, and recover interrupted work.

A typed handler can serve HTTP, MCP, RPC, queues, and local dispatch through the
same authorization and guard pipeline. Aggregates commit authoritative decisions
with optimistic concurrency. Projectors update read models with atomic checkpoints.
Reactors coordinate follow-up work using committed outcomes and stable identities.

## Install

Packages are available from the Cntryl GitHub Packages feed. Follow the
[feed and credential setup](docs/getting-started.md#configure-package-access) before installing.

```sh
dotnet add package Cntryl.Portia.AspNetCore
dotnet add package Cntryl.Portia.Analyzers
```

These are the starting packages for an HTTP host with compile-time registration
and diagnostics. Use `Cntryl.Portia.DependencyInjection` to compose a host without
HTTP, `Cntryl.Portia.Fitz` for Fitz persistence and transports, and
`Cntryl.Portia.Cassie` for Cassie projection repositories. Keep the Portia
packages on the same version.

## Start with a business rule

Run the [Accounts tests](docs/getting-started.md#1-make-the-rule-executable) to see a deposit
accepted or rejected, then trace the command and its balance query through the
[Accounts example](example/README.md). Use the [coding agent recipes](docs/agent-recipes.md)
to extend the feature with clear boundaries and tests.

## Guides

| Task | Guide |
| --- | --- |
| Decide and save a business change | [Aggregate decisions](docs/aggregates.md) · [Agent recipes](docs/agent-recipes.md) |
| Compose an API or worker | [Application setup](docs/application-setup.md) · [Project structure](docs/project-structure.md) |
| Define a request and authorize its actor | [Contracts](docs/contract-attributes.md) · [Request pipeline](docs/request-pipeline.md) · [Request identities](docs/request-identities.md) |
| Apply events and coordinate decisions across aggregates | [Projectors and reactors](docs/projectors-and-reactors.md) · [Validation authority](docs/validation-authority.md) |
| Use a backend for projections | [Cassie repositories](docs/cassie-projections.md) · [Projection store contract](docs/projectors-and-reactors.md) |
| Expose requests and describe contracts | [HTTP](docs/http.md) · [MCP](docs/mcp.md) · [OpenAPI](docs/openapi-descriptions.md) |
| Connect application services | [Data protection](docs/data-protection.md) · [Secrets](docs/secrets.md) · [Object storage](docs/object-storage.md) · [Mail and SMS](docs/communications.md) |
| Test, deploy, or troubleshoot | [Testing](docs/testing.md) · [Operations](docs/operations.md) · [Observability](docs/observability.md) · [Native AOT](docs/native-aot.md) |
| Understand framework boundaries | [Scope](docs/scope.md) · [Design decisions](docs/design-decisions.md) |

## Choose a Fitz primitive

| Use | When |
| --- | --- |
| Event streams | Store authoritative aggregate history for replay. Each append is atomic within one stream. |
| KV | Store keyed current state, derived data, or processor checkpoints. |
| Queues | Send work to one competing consumer. Accepted work can be lost or redelivered after a crash. Use a committed event when the work must survive a crash. |
| Notices | Notify subscribers. Each subscribed replica can receive the notice. |
| Schedules | Trigger work at a time or on a recurrence. A received Fitz firing can be lost on process failure. |

See [Fitz integration](docs/fitz.md) for delivery and persistence details.

## Development

Run a service-free check from the repository root with the .NET 11 SDK.

```sh
dotnet test --solution Portia.slnx -c Release \
  --filter-not-trait Category=BrokerIntegration --filter-not-trait Category=StorageIntegration \
  --filter-not-trait Category=CassieIntegration --filter-not-trait Category=DurabilityIntegration
```

See [Contributing](CONTRIBUTING.md) for hosted integration checks and formatting,
and the [changelog](CHANGELOG.md) for release history.

Portia is licensed under [Apache 2.0](LICENSE).
