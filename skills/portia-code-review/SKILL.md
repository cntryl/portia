---
name: portia-code-review
description: Review a Portia application change for decision ownership, authorization, transaction and checkpoint boundaries, replay, and failure recovery. Use when reviewing a diff, pull request, or specific code path in a Portia app.
license: Apache-2.0
---

# Review Portia application code

Read the diff, applicable repository instructions, and affected tests. Identify the Portia versions
and provider bindings the application uses. Check examples and APIs against those versions before
applying a rule. Follow the repository's review and verification workflow.

## Completion criteria

Review only claims supported by a traced configured path. For each changed guarantee, report either
an actionable defect or the focused evidence that proves the guarantee and the checks not run.

## Architectural review — trace ownership and commits

Find the normal entry point and follow the actor, registered handler, ports, and concrete provider
to the business decision, committed facts, and caller-visible outcome.

Apply the matching design and test skill before assessing a finding: aggregate, command,
project structure, event, request authorization, validation authority, query, projector,
reactor, test-design, or test-authoring. Do not report style or naming
as a defect unless it violates a documented contract or obscures ownership and replay.

| Change | What to trace and verify |
| --- | --- |
| Command or aggregate | Follow authorization to the owning write. Identify the invariant, stream, exact-retry behavior, and what bounds replay. |
| Query | Check tenant and resource authorization before protected reads. Trace the evidence for successful, absent, and unconfirmed results. Verify the selected read model and freshness match what the caller needs. |
| Reactor | Follow the committed trigger through each effect and any parent transition. Find the stable effect identity and the receiver's replay behavior. Verify required work finishes before checkpoint advancement. |
| Projector | Follow the model writes and checkpoint to the scoped adapter and transaction. Trace source order and read and write isolation when a rebuild can overlap serving traffic. |

### Check placement by ownership

For a new helper or record in `Values/` or `Execution/`, inspect its production callers.
Ask what changes when the type changes. An immutable business value with its own meaning belongs
in Values. A projected row or response shape belongs in Models. A guard, pipeline step, or
named workflow coordinator belongs in Execution. A pure business rule belongs with its owning
aggregate or in the feature's Rules when several participants use it.

For example, a projected balance with source positions changes when the projection changes, so
put it in Models. A retry schedule that the owner and a query both calculate belongs in shared
feature Rules, while the command or reactor still coordinates the action. If a type mixes policy,
data access, and coordination, propose the smallest split that gives each part a clear owner.

### Check composition and what the analyzers prove

When multiple hosts run the same feature, follow the shared composition for actor policy,
provider bindings, and checkpoint identities. Verify which entry points expose each request
and which host actually starts its workload. If the host offers test or development providers,
check that production startup rejects that configuration.

Use enabled analyzers for known boundaries. `PORTIA033` checks actor marker declarations in
opted-in projects. `PORTIA035` checks that GET mappings use a read-only request or an explicit
side-effect allowance. `PORTIA212` checks statically bound aggregate calls from queries and
reactors in the same compilation. With `PortiaCommandBoundaries` enabled, check multiple or repeated
saves (`PORTIA218`, `PORTIA223`) and conditional saves (`PORTIA224`, `PORTIA225`). Trace the success
path through `CommitOnSuccess` and remember that `Commit` can persist a refusal. Review foreign
commits, raw stream access, nested command dispatch and ignored results (`PORTIA219`–`PORTIA222`).
Follow helpers during review and preserve advisory reads. Check the application's
rules and registrations, then use code and tests to verify ownership, history bounds, replay, and I/O cost.

## Adversarial review — trace a failure against each changed guarantee

For a rule threatened by a stale or competing write, trace both decisions to the owning append.
When a workflow crosses owners, trace a case in which preflight succeeds and the participant later
refuses. The parent must resolve from the committed refusal. An unresolved participant result must
leave the workflow pending. When an effect or commit can succeed before a reply is lost, trace a
retry under the original identity and verify it can recover the committed result.

For a lifecycle change, trace any cycle that still appends after the business process ends.
For a change-feed read, trace catch-up through unrelated events and access revocation during a
resync. For a projection write change, trace how the largest supported fact stages rows and
commits progress. Use the cases relevant to the change and state the observable failure.

If projection rows and progress commit separately, report the split commit even when overwriting a
row on replay is idempotent. For a projector, trace a fault at the commit boundary and identify
what proves the row and checkpoint keep their prior values before replay. If the target can only
commit independently, use a reactor with replay-safe delivery.

## Report findings the author can act on

Order findings by concrete business impact using this severity rubric:

| Severity | Criteria |
| --- | --- |
| `Blocker` | Direct exposure of protected data, cross-tenant read/write, authorization bypass, or broken authoritative decision / split-commit corruption. |
| `Major` | Lost-reply/replay hazard, unbounded stream growth, missing refusal/compensation/intervention resolution, or silent read-model absence/freshness lie. |
| `Minor` | Missing regression coverage on a changed guarantee, misplaced ownership that obscures maintenance, or unverified provider boundary. |

For each finding, report: **severity**, **file:line**, **triggering sequence**, **caller-visible
or committed consequence**, and **concrete fix or regression test**. Use the stated business rules
and mark any unknown policy that could change the result. Identify any existing test that exercises
the configured path and asserts the required outcome. Run the relevant check when the review
workflow authorizes it. Distinguish defects shown by the configured path from missing test
coverage, and report which checks ran and which still need execution.

## Good example — show how a concurrent reservation breaks the order

> **Blocker** — `OrderReactor.cs:42`: `OrderPlaced` confirms the order after reading available
> stock. A competing order can reserve the unit immediately after that read, leaving this order
> confirmed without a reservation. Keep the order pending until `ReserveInventory` returns its
> matching committed decision, and add a race test verifying refusal records `OrderRejected`
> before the checkpoint advances.

## Bad example — infer replay safety from an ID helper

“The reactor calls `CreateEffectId`, so delivery is idempotent.” The helper yields a stable ID. The
review still needs to trace how the receiver looks up the committed outcome and how the reactor
recovers it after a lost reply.

## Evidence to produce

For each finding, report the triggering sequence, the caller-visible or committed consequence,
the configured path that exposes it, and the regression test that proves the fix. For each
changed guarantee without a finding, identify the existing or missing test and the check that ran.
Distinguish a demonstrated defect from absent coverage and list any provider or host check that
could not run.
