---
name: portia-code-review
description: Review a Portia application change for decision ownership, authorization, transaction and checkpoint boundaries, replay, and failure recovery. Use when reviewing a diff, pull request, or specific code path in a Portia app.
license: Apache-2.0
---

# Review Portia application code

Read the diff, applicable repository instructions, and affected tests. Find the normal entry point
and trace the actor, business decision, committed facts, and caller-visible outcome. Follow the
registered handler, ports, and provider bindings for the changed path.

## Follow the guarantees the change relies on

| Change | What to trace and verify |
| --- | --- |
| Command or aggregate | Follow authorization to the owning write. Identify the invariant, stream, exact-retry behavior, and what bounds replay. Exercise stale or competing writes when they can break the rule. |
| Query | Check tenant and resource authorization before protected reads. Trace the evidence for successful, absent, and unconfirmed results. Verify the selected read model and freshness match what the caller needs. |
| Reactor | Follow the committed trigger through each effect and any parent transition. Find the stable effect identity and the receiver's replay behavior. Verify required work finishes before checkpoint advancement. |
| Projector | Follow the model writes and checkpoint to the scoped adapter and transaction. Verify rollback, source order, and replay from committed progress. Trace read and write isolation when a rebuild can overlap serving traffic. |

When a workflow crosses owners, trace a case in which preflight succeeds and the participant later
refuses. The parent must resolve from the committed refusal. An unresolved participant result must
leave the workflow pending. When an effect or commit can succeed before a reply is lost, trace a
retry under the original identity and verify it can recover the committed result.

If projection rows and progress commit separately, report the split commit even when overwriting a
row on replay is idempotent. Use one transaction for a projector. Test a fault at the commit
boundary and assert that both the row and checkpoint still have their prior values before replay.
If the target can only commit independently, use a reactor with replay-safe delivery.

## Report findings the author can act on

Group the findings before writing the review. Start with direct exposure of protected data or
cross-tenant writes. Follow with incorrect authoritative decisions, then recoverable read-model
errors. Apply concrete business impact within each group. Check the order before sending the review.

For each finding, give its severity, file and line, triggering sequence, caller-visible or committed
consequence, and a fix or regression test. Use the stated business rules and mark any unknown policy
that could change the result. Distinguish a defect demonstrated by the code from a test gap. State
which checks ran and which contract remains unverified.

## Good example — show how a concurrent reservation breaks the order

“The reactor confirms the order after reading available stock. A competing order can reserve the
unit immediately after that read, leaving this order confirmed without a reservation. Keep it
pending until `ReserveInventory` returns its matching committed decision. Test the race and verify
that a refusal records `OrderRejected` before the checkpoint advances.”
[Executable reservation race](https://github.com/cntryl/portia/blob/main/test/Portia.Tests/Operations/OperationalValidationAuthorityTests.cs)

## Bad example — infer replay safety from an ID helper

“The reactor calls `CreateEffectId`, so delivery is idempotent.” The helper yields a stable ID. The
review still needs to trace how the receiver looks up the committed outcome and how the reactor
recovers it after a lost reply.
