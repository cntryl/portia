---
name: portia-application-design
description: Route Portia application work to the smallest set of design, implementation, review, and testing skills. Use first for any Portia feature, repair, review, or test request when the correct component skills are not already explicit.
license: Apache-2.0
---

# Route Portia application work

Start from the business promise, the owner that can commit the decision, and the observable
outcome. Name the failure before choosing an implementation. Then load only the skills below
that control a decision present in the work.

## Completion criteria

Routing is complete when every changed guarantee has one selected component skill and no selected
skill governs an absent decision.

## Select the component skills

| Prompt or change | Load first | Load with it when relevant |
| --- | --- | --- |
| New invariant, aggregate root, entity, stream identity, lifecycle, or growing history | `portia-aggregate-design` | `portia-command-design` for caller input; `portia-event-design` for new facts |
| New or changed command, retry, refusal, expected revision, or caller outcome | `portia-command-design` | `portia-aggregate-design` for ownership; `portia-request-authorization` for access |
| Scheduled reconciliation or command fan-out | `portia-command-design` | `portia-request-authorization` for scheduled authority; `portia-reactor-design` and `portia-validation-authority` for a durable batch outcome |
| New event, payload, discriminator, event schema, or upcaster | `portia-event-design` | `portia-aggregate-design` for the committing decision |
| New query, read model, absence, freshness, pagination, or change feed | `portia-query-design` | `portia-projector-design` when facts build the model; `portia-request-authorization` for access |
| Projection, checkpoint, rebuild, native query, or custom storage adapter | `portia-projector-design` | `portia-query-design` for the served promise; `portia-event-design` for fact ordering |
| Reactor, effect delivery, lost reply, receiver replay, or multiple event handlers | `portia-reactor-design` | `portia-validation-authority` when another owner controls completion |
| Work crossing aggregates or external participants | `portia-validation-authority` | `portia-aggregate-design`, `portia-reactor-design`, and `portia-command-design` |
| Actor, tenant, permission, signed link, guard, HTTP, MCP, queue, or schedule access | `portia-request-authorization` | `portia-command-design` or `portia-query-design` for request semantics |
| Project, feature, folder, dependency, file, or namespace placement | `portia-project-structure` | The skill for the component being moved |
| Review a diff, pull request, or production code path | `portia-code-review` | Every component skill named by the review |
| Choose unit, component, provider, or hosted test boundaries or split a test project | `portia-test-design` | Every component skill whose guarantee is being proved |
| Author, structure, fake, or run a chosen test case | `portia-test-authoring` | The component skill that defines the outcome |

Use [`portia-test-authoring`](../portia-test-authoring/SKILL.md) after the boundary and the component
contracts are explicit. It structures the RED test, substitutes, scenarios, and the correct
service-free or provider-backed run.

## Route combinations, not every named concept

Load a second skill only when it adds an independent decision:

- A command repair that preserves the owner and event contract needs `portia-command-design`;
  add `portia-aggregate-design` only when the invariant, identity, or replay bound changes.
- A projection change needs `portia-projector-design`; add `portia-query-design` only when the
  caller-visible freshness, absence, paging, or authorization promise changes.
- A reactor change needs `portia-reactor-design`; add `portia-validation-authority` only when
  completion consumes another participant's acceptance or refusal.
- `portia-code-review` coordinates review, but the component skill defines the requirement
  against which a finding is judged.
- For an ambiguous bug or incident report, start with `portia-code-review` to trace the failing
  path, then load only the component skill that owns the broken guarantee.

## Evidence for the route

Before editing, state the selected skills and the reason each is necessary. Discard a skill
when it does not govern a decision in the task. Before completion, map each changed guarantee
to one focused test and report the caller, commit, or checkpoint outcome after failure.
