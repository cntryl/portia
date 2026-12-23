# Reactor command outcomes

[Issue #416](https://github.com/cntryl/portia/issues/416) asks how to reduce the policy each
reactor repeats after sending a command. The consuming workflow still needs to know whether
the owning participant accepted, declined, or left the operation unresolved.

## Keep the decision with the participant

Start with a typed `Result<T>` whose value describes the participant's committed outcome.
The application owns the outcome type. A reservation command, for example, can return its
recorded acceptance or recorded refusal with the stable reservation ID. The owner recognizes
an exact repeat and returns its original outcome. An obsolete operation should only complete
as a no-op when the owner can establish that no required work remains.

| Participant answer | Receiver's evidence | Reactor progress |
| --- | --- | --- |
| Accepted or already applied | The participant's committed outcome for the same identity and intent | Complete after the parent records any state transition that depends on the outcome. |
| Declined | The participant's committed refusal | Complete after recording the parent rejection, compensation, or intervention required by this workflow. |
| Temporarily unavailable | No confirmed business outcome | Keep progress unchanged and let Portia's bounded retry policy run. |
| Authorization, contract, or indeterminate failure | The decision remains unresolved | Keep progress unchanged. The workload stops where it is. [Diagnose the cause and restart it](operations.md#diagnose-and-recover). |

A generic error kind cannot determine this table. A conflict may mean that a previous attempt
already succeeded, that a competing owner made a different decision, or that the operation
still needs reconciliation. The command that owns the relevant state can represent which
case occurred. A failed reactor `Result` still leaves its checkpoint unchanged.

Call the typed `IRequestBus.SendAsync(command, context, ct)` overload when the reactor needs
the participant's result. Passing the reactor context carries the system actor and causation.
Return the failure if the outcome is unresolved. On success, pass the decision to the parent
command with its own stable effect identity and return that command's result.

## Verify a consumer before extracting a helper

1. Pick one workflow that currently groups command errors by kind. Give its participant a
   typed outcome and keep its present authorization, operation identity, and replay rules.
2. Exercise the case where advisory validation passes and the participant later declines.
   Show the parent stays pending until it records rejection or another explicit resolution.
   Replay the reaction with the original identity and assert that it creates no duplicate
   business effect.
3. Interrupt the reaction after the participant commits but before the parent records its
   resolution. Replay should recognize the participant's outcome and finish the parent's
   work. An unknown outcome requires reconciliation under the original identity.
4. Compare the resulting call sites with a second workflow. Extract a framework helper only
   if it removes repeated mechanics without encoding an application's refusal policy.

The [reservation tests](../test/Portia.Tests/Operations/OperationalValidationAuthorityTests.cs)
run the typed reservation and parent commands through the request bus. They cover an advisory
race and an interrupted parent write. Replay completes the parent rejection once after the
participant's refusal commits. The
[consumer effect test](../test/Portia.Core.Tests/Processing/ReactorEffectPatternsTests.cs)
covers loss of the participant's response after commit.

A card reactor might consider an already-resolved card finished, while an enrollment reactor
might need to record that the learner no longer qualifies. Both can consume explicit receiver
outcomes. Their completion rules belong to the workflows. Typed dispatch and returning the parent
command result cover the shared mechanics observed here.

The [retry and recovery contract](projectors-and-reactors.md#results-and-failure-recovery) and
[processor operations](operations.md#when-a-processor-fails) already cover unresolved processing.

## Evaluate durable parking separately

Consider parking only for an effect the application explicitly declares independent of later
events. That decision must establish who owns the pending effect after normal cursor progress
advances, how a person can find it, and which later operations must wait for it.

Any future parking API needs a distinct, explicit disposition. A failed result continues to
block progress. The fenced write that advances progress must also commit a recovery record
with the source and effect identities. A worker losing the commit response reconciles the
record before replay. An operator can inspect and replay that parked effect with its original
identity, without rewinding ordinary processing or fulfilling a dependent business operation
prematurely. Keep the record visible until the owner settles the effect.

Qualify parking against a real independent-effect use case, two workers competing for
ownership, and a crash on either side of the progress commit. The test must prove that a
dependent workflow stays unresolved throughout recovery.
