---
name: portia-aggregate-design
description: Design or review a Portia aggregate's invariant, stream identity, lifecycle, replay state, and history bound. Use when introducing a root, moving an invariant, adding owned child state, or investigating a growing stream.
license: Apache-2.0
---

# Design Portia aggregates

Start with a business promise that two competing writes could break. Name the decision, the state
it needs, and the stable stream identity that can commit the decision atomically.

## Choose the owner and bound its history

1. Keep decisions together when they must consult and change the same state in one commit.
   Keep a child inside the root when it participates in that invariant. Give an independently
   committed lifecycle its own owner. When a required condition has a different owner, record
   a pending workflow state and resolve it from that participant's committed outcome.
2. List the allowed transitions by starting state, action, committed fact, and next state. For
   each identity, list which actions, refusals, and retries can append. Identify the business
   limit, terminal state, or explicit rollover that bounds event count, event size, and the state
   replayed from them. If independent operations grow the stream indefinitely, identify their
   own lifecycles. For rollover, specify how the successor gets authority while competing or
   interrupted operations are still possible.
3. Keep the decision's state private. Rebuild it deterministically in `On<TEvent>` handlers and
   apply the business rules in the command methods that decide what to record. Treat a projection
   or a read from another stream as advisory. On a stale append, report the conflict. Reload
   committed state before deciding whether to retry. Reconcile unknown commits under the original
   operation identity before attempting another write.

## Good example — Accounts owns opening and each transaction owns posting

An account ID records one `AccountOpened`. A transaction ID records at most one `TransactionPosted`.
Two independent deposits use separate transaction streams. Each can confirm its own exact retry.
The balance projector sums the committed postings for the account. If a feature must prohibit
overdrafts, give available funds an authoritative owner and require its committed decision.

For single-use capacity, a stock unit records its offer and winning reservation. A contender
that arrives after the win can read the committed winner to establish its refusal. The losing
order records its own rejection after matching it to the pending reservation. A lost reply leaves
that order pending until replay under the same operation ID recovers the decision. Distinct losers
and exact retries leave the stock unit at two facts. Competing attempts both write against the stock
unit's expected stream position, so only one can commit the winning fact.

## Bad example — one account stream owns all activity

An account root records every posting, receipt attempt, and notification under the account ID,
even though opening, posting, and receipt delivery have independent decisions. The thousandth
deposit now rehydrates the history of the other 999 deposits and their effects. Move each
independent decision to its own identity and derive account-wide views in a projection. A snapshot
can reduce hydration work while the shared stream still couples writes for all three lifecycles.

## Evidence to produce

- Use `AggregateScenario<T>` to seed committed facts and exercise the permitted transition,
  refusal, and exact replay. Assert which facts the decision emits and which state replay restores.
- Through the command path, send independent operations and repeat one under the same identity.
  Include distinct refused attempts when refusal can grow history. Assert each owner's facts and an
  empty next stream offset. Explain how the business lifecycle also bounds the size of replayed data.
  [Accounts history test](https://github.com/cntryl/portia/blob/main/example/test/Acme.Accounts.Core.Tests/AccountFeatureTests.cs)
- If concurrent writes can violate the invariant, exercise the competing operations and verify the
  committed outcome preserves it. For a cross-owner rule, prove an advisory check can pass before
  a participant refuses. Assert the parent stays pending while the outcome is unknown, then
  records the required resolution once on replay. [Reservation tests](https://github.com/cntryl/portia/blob/main/test/Portia.Tests/Operations/OperationalValidationAuthorityTests.cs)
