# Build a Portia feature with a coding agent

Give the agent a business promise and a case that could break it. For example, ask it to reject a
zero deposit while preserving the existing balance and recording no funds-deposited event. Ask it
to show where the rule is enforced and which test proves it. Use the [developer journey](getting-started.md)
to see the existing Accounts feature run.

## Give the agent a feature brief

Use the [Portia testing prompt](testing.md#prompt-for-a-coding-agent) when the task is to add or
review tests. It includes the packages, test project boundaries, and evidence the agent should
produce.

| Decision | What the human specifies |
| --- | --- |
| Business rule | What must always be true. Include a valid example and a refusal. |
| Decision owner | The account, order, or other business record that can enforce the rule in one write. |
| Access | Who may ask for the decision and which tenant and resource they may affect. |
| Evidence | What committed fact proves success, rejection, or completion. |
| Recovery | What the caller sees after a timeout, how a retry keeps its identity, and when an operator is needed. |
| Performance | Which operation needs a latency, throughput, or freshness target and under what load. |

Ask the agent to find the closest implementation and its public entry point before changing code.
It should return the affected rule, the owner, the test that will fail, and the highest-risk
assumption that still needs human confirmation. Let it use local naming and layout. Use the
[Accounts composition] and [Portia project structure](project-structure.md) when the project has
yet to establish its conventions.

## Add or change an account rule

1. Find the authoritative command and its aggregate. Start with [Account] and the
   [command handler], which uses `IAggregateExecutor` to hydrate, decide, and commit.
2. Add an `AggregateScenario<T>` case for the boundary and its adjacent valid value. Assert the
   decision and the resulting events. Make the invalid case prove that the balance and recorded
   facts are preserved. [Account feature tests]
3. Keep actor and resource access in the authorization pipeline. Give preflight guards read-only
   dependencies. Keep the consistency rule inside the authoritative command where concurrent
   changes are considered. [Request pipeline](request-pipeline.md)
4. Register concrete components in the existing feature composition. Verify the rule through the
   public command entry point if dispatch, authorization, or HTTP mapping changed. Run the affected
   tests with the repository's warnings and analyzers enabled. [Accounts composition] ·
   [Testing](testing.md)

Run the existing rejection case before changing the rule.

```sh
dotnet test --project example/test/Portia.Accounts.Core.Tests/Portia.Accounts.Core.Tests.csproj -c Release \
  --filter-method '*ShouldKeepBalanceUnchangedGivenZeroDepositWhenDepositing'
```

A request result and a commit are separate decisions. Select the intended `AggregateOutcome` and
assert what the operation records. Use the existing idempotent open tests for a repeat that succeeds
without recording another opening. [Aggregate decisions](aggregates.md) · [Account feature tests]

## Add a query or a projection

1. Name the information the caller needs and how stale it may be. Shape a read model and place its
   query behind a read-only repository interface. [Account read model and projector]
2. Apply committed facts in a deterministic projector. Store its changes and source checkpoint in
   the same backend transaction. Include the component, tenant and pattern, and rebuild generation
   when selecting the stored model and checkpoint. [Projectors and reactors](projectors-and-reactors.md)
3. Test two facts in source order, the projected value, and the checkpoint. For a lifecycle change,
   verify that a worker starting late or restarting catches up from committed progress.
   [Account feature tests] · [Accounts host tests]
4. Give a quoted query latency or catch-up rate only after measuring a representative workload.
   Include the backend, event and tenant counts, batch settings, and projection freshness with
   the timing. [Performance and scaling](performance-and-scaling.md)

## Coordinate decisions across business records

1. Describe the local rules each participant can enforce and the committed outcomes the parent
   operation requires. Specify a visible pending state before issuing follow-up requests.
2. Treat a lookup outside the write boundary as preflight. Even after the lookup succeeds,
   dispatch an authoritative participant command with a stable business operation ID.
3. Apply the committed outcome through the parent aggregate's command. Record a rejection,
   compensation request, or intervention outcome when a participant refuses. A missing response
   keeps the operation pending until its outcome can be reconciled.
4. On replay, reuse the same command and effect identity and reconcile the participant's stored
   decision. Return processing success once the required business decision is recorded. A failed
   processing result means work remains incomplete and the processor cannot advance.
5. Write the race first. Let the preflight pass, let another operation consume the resource,
   and replay the original trigger. Assert one durable refusal, one terminal parent decision,
   and no completion without the required positive outcome. [Validation authority] ·
   [Executable reservation race]

## Diagnose a failed processor

Read its current checkpoint and failure evidence before deciding where to retry. A successful read
from a projection describes observed progress. For an unconfirmed commit, reload the authoritative
checkpoint before replaying. Keep the failed source set and effect identities through repair.
Verify the original failure and the outcome after a bounded retry or an operator-approved repair.
[Processor operations](operations.md) · [Workload execution design](workload-execution-design.md)

When handing back a change, state the business promise, its decision owner, the proof from tests,
and any unverified behavior. If performance was part of the brief, include the measured result
and the conditions that produced it.

[Account]: ../example/src/Portia.Accounts.Core/Accounts/Account.cs
[command handler]: ../example/src/Portia.Accounts.Core/Accounts/AccountRequests.cs
[Accounts composition]: ../example/src/Portia.Accounts.Core/Accounts/AccountFeature.cs
[Account read model and projector]: ../example/src/Portia.Accounts.Core/Accounts/AccountProjection.cs
[Account feature tests]: ../example/test/Portia.Accounts.Core.Tests/AccountFeatureTests.cs
[Accounts host tests]: ../example/test/Portia.Accounts.Functional.Tests/AccountHostTests.cs
[Validation authority]: validation-authority.md
[Executable reservation race]: ../test/Portia.Tests/Operations/OperationalValidationAuthorityTests.cs
