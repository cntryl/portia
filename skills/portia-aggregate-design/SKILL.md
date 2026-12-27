---
name: portia-aggregate-design
description: Design or review a Portia aggregate's invariant, stream identity, lifecycle, replay state, and history bound. Use when introducing a root, moving an invariant, adding owned child state, or investigating a growing stream.
license: Apache-2.0
---

# Design Portia aggregates

Start with a business promise that two competing writes could break. Name the decision, the state
it needs, and the stable stream identity that can commit the decision atomically.
Portia rehydrates from the aggregate's event stream and deliberately excludes snapshots, so every
aggregate stream must have a bounded history.

## Completion criteria

The design is complete when the invariant, atomic owner, identity, lifecycle bound, replay state,
and retry behavior are all explicit and independent lifecycles have separate owners.

## Use entities to organize an aggregate, not to widen its boundary

An entity is a stable, meaningful child inside one aggregate. Use it to give a dense invariant
its own state and behavior, not to create an independently persisted aggregate or stream.
The aggregate root owns the entity's identity, replay, validation, and commit. Give an entity
a stable domain ID only when that identity matters in commands or events; do not add IDs merely
to mirror a database row or collection position.

| Use an entity | Do not use an entity |
| --- | --- |
| A child participates in the root's atomic invariant and its transitions depend on root state. | A child has an independent lifecycle or can commit its own fact without the root. |
| It can hide a separate rule, state machine, or collection of methods that would make the root unreadable. | It is only a field grouping or data bag with no identity or behavior. |
| It resolves a stable business identity inside the stream, such as a line, reservation, license, or participant. | It maps one command to one database row and crosses aggregate boundaries independently. |

Keep entity methods behind aggregate operations. Rehydrate entity state only from the aggregate's
owned events in `On<TEvent>` handlers. An entity must not load a repository, receive a service,
query another stream, or append events of its own. The root decides whether an operation is
allowed, replays the relevant entities, applies the entity rule, and raises a fact for its atomic commit.
Two entities that participate in one invariant can coordinate inside the same aggregate decision;
entities with independent invariants get separate aggregates or streams.

Use an entity where the rule has a real lifecycle, but keep the root as the consistency boundary:

```csharp
public sealed class Fulfillment : Aggregate
{
    readonly Dictionary<Uuid, FulfillmentLine> _lines = [];

    public Fulfillment(Uuid id, EventStreamAddress stream) : base(id, stream)
    {
        On<FulfillmentLineAdded>(line => _lines.Add(line.LineId,
            FulfillmentLine.Restore(line.LineId, line.ItemId, line.Quantity)));
    }

    public Result AddLine(Uuid lineId, Uuid itemId, int quantity)
    {
        if (_lines.TryGetValue(lineId, out var line))
            return line.Confirm(itemId, quantity);

        var result = FulfillmentLine.Accept(lineId, itemId, quantity);
        if (!result.IsSuccess)
            return result;

        RaiseEvent(new FulfillmentLineAdded(lineId, itemId, quantity));
        return Result.Success;
    }
}
```

The lines are entities only because line IDs, replayed state, and line-level transitions matter.
The whole fulfillment stream is the atomic owner. If a line can be added, priced, refunded, or
closed independently, give that lifecycle its own aggregate unless it must share the fulfillment
root's invariant in every commit.

Split a dense root into entities when the split reduces rule complexity and preserves one atomic
invariant. Split an aggregate into separate owners when independent operations create independent
commit histories, the state is not needed for the shared invariant, or stale cross-owner state
would be mistaken for a consistency guarantee.

An entity is not a replay or ownership escape hatch. Do not create entity streams, entity
aggregate classes, or entity-level optimistic concurrency inside a parent aggregate. Assert the
entity's operations through the root's public command path and scenario, including exact retries,
conflicting IDs, terminal states, and replay. The entity's private state must be recoverable
from facts already committed in the root stream.

## Choose the owner and bound its history

1. Keep decisions together when they must consult and change the same state in one commit.
   Keep a child inside the root when it participates in that invariant. Give an independently
   committed lifecycle its own owner. When a required condition has a different owner, record
   a pending workflow state and resolve it from that participant's committed outcome. For a
   reservation that can be renewed or reassigned, match release to the committed grant it affects.
2. List the allowed transitions by starting state, action, committed fact, and next state. For
   each identity, list which actions, refusals, and retries can append. Identify the business
   limit, terminal state, or explicit rollover that bounds event count, event size, and the state
   replayed from them. If independent operations have their own lifecycles, give each operation a
   stream. If a shared invariant continues across bounded business periods, close the current owner
   and transfer authority through an explicit business rollover. Specify which owner may accept a
   write during the transition and how recovery preserves that rule after an interruption. Include
   every command still allowed after a terminal decision, even administrative actions. For each
   repeatable transition or cycle, show what limits further appends.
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

For single-use capacity, a stock unit records its offer and winning reservation. A contender that
arrives after the win reads the committed winner to establish its refusal, leaving the stock unit
at two facts regardless of distinct losers or exact retries. Competing attempts write against the
stock unit's expected stream position so only one commits. Use
[validation-authority](../portia-validation-authority/SKILL.md) for how the parent workflow
resolves that committed outcome.

## Bad example — one account stream owns all activity

An account root records every posting, receipt attempt, and notification under the account ID,
even though opening, posting, and receipt delivery have independent decisions. The thousandth
deposit now rehydrates the history of the other 999 deposits and their effects. Move each
independent posting to its own identity, let the receipt workflow own its delivery, and derive the
account-wide view in a projection. Keep changes that enforce a shared invariant under its owner.

A completed shipment can still alternate between hidden and visible. If those actions append to
the fulfillment stream, old shipments keep accumulating history after dispatch ends. Identify
who owns visibility, how long that duty lasts, and what bounds the facts its owner replays.

## Evidence to produce

- Use `AggregateScenario<T>` to seed committed facts and exercise the permitted transition,
  refusal, and exact replay. Assert which facts the decision emits and which state replay restores.
- Through the command path, send independent operations and repeat one under the same identity.
  Include distinct refused attempts when refusal can grow history. Assert each owner's facts and an
  empty next stream offset. Explain how the business lifecycle also bounds the size of replayed data.
- If concurrent writes can violate the invariant, exercise the competing operations and verify the
  committed outcome preserves it. For a cross-owner rule, prove an advisory check can pass before
  a participant refuses, and that the parent stays pending until it records the committed resolution
  once on replay.
- Exercise any actions still available after the terminal decision and verify the append bound.
  When reservations can be reassigned, replay a release for the old grant after the new grant
  commits. Assert the new grant still holds.
