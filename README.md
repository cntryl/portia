# Portia

Portia is a .NET 11 framework for business applications that need to enforce rules, explain
decisions, and recover interrupted work. Start with the decision the business needs to make.
An aggregate owns the rules and state transitions that must commit together. Projectors turn
committed events into queryable state. Reactors coordinate follow-up work using stable identities
and committed outcomes. HTTP, MCP, RPC, queues, and local dispatch share the typed request pipeline.

## Start with Accounts

Run the [Accounts tests and deposit demo](example/README.md). The [developer journey](docs/getting-started.md)
follows the same deposit from the caller's authorization to the ledger commit and the worker's
recovery. Use [agent recipes and installable skills](docs/agent-recipes.md) to extend the feature.

## Install

[Configure the Cntryl GitHub Packages feed](docs/getting-started.md#configure-package-access)
before restoring. Start an HTTP application with:

```sh
dotnet add package Cntryl.Portia.AspNetCore
dotnet add package Cntryl.Portia.Analyzers
```

[Choose packages for your hosts and providers](docs/application-setup.md#choose-packages).
Keep Portia packages on the same version.

## Guides

| Task | Guide |
| --- | --- |
| Model decisions, coordinate owners, and evolve events | [Aggregate modeling](docs/aggregates.md#model-the-decision) · [Validation authority](docs/validation-authority.md) · [Event evolution](docs/event-evolution.md) |
| Compose application features, hosts, and adapters | [Application setup](docs/application-setup.md) · [Project structure](docs/project-structure.md) |
| Define and authorize requests | [Contracts](docs/contract-attributes.md) · [Request pipeline](docs/request-pipeline.md) · [Request identities](docs/request-identities.md) |
| Expose requests over HTTP, MCP, or Fitz | [HTTP](docs/http.md) · [MCP](docs/mcp.md) · [Fitz](docs/fitz.md) |
| Project events and coordinate follow-up work | [Projectors and reactors](docs/projectors-and-reactors.md) · [Cassie](docs/cassie-projections.md) |
| Connect application services | [Data protection](https://github.com/cntryl/portia-integrations/blob/main/docs/data-protection.md) · [Secrets](https://github.com/cntryl/portia-integrations/blob/main/docs/secrets.md) · [Object storage](https://github.com/cntryl/portia-integrations/blob/main/docs/object-storage.md) · [Mail and SMS](https://github.com/cntryl/portia-integrations/blob/main/docs/communications.md) |
| Test, deploy, or troubleshoot | [Testing](docs/testing.md) · [Operations](docs/operations.md) · [Observability](docs/observability.md) · [Native AOT](docs/native-aot.md) |

See [Contributing](CONTRIBUTING.md) for repository checks, [Design decisions](docs/design-decisions.md)
for framework contracts, and the [changelog](CHANGELOG.md) for releases.

Portia is licensed under [Apache 2.0](LICENSE).
