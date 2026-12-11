---
name: portia-event-design
description: Design or review a Portia domain event's completed business fact, stable identity, payload, metadata, schema evolution, and replay use. Use when introducing an event, changing a payload or discriminator, or adding a JSON upcaster.
license: Apache-2.0
---

# Design Portia domain events

Trace the aggregate decision that commits the event and the consumers that interpret it.
An event is the durable fact that establishes an owner, lifecycle transition, refusal, or
other completed business outcome. It is not a command copy, a read model, a notification
request, or a mutable snapshot.

Use the [aggregate-design skill](../portia-aggregate-design/SKILL.md) to confirm the owner,
the [command-design skill](../portia-command-design/SKILL.md) to distinguish intent from outcome,
and the [projector-design skill](../portia-projector-design/SKILL.md) or
[reactor-design skill](../portia-reactor-design/SKILL.md) to distinguish derived state from effects.

## Completion criteria

The event contract is complete when one past-tense fact, its authoritative decision, stable wire
identity, replay evidence, metadata boundary, schema version, and consumers are unambiguous.

## Start from the business timeline

Before naming classes, walk the business timeline in order and separate committed facts from
actor intent, policies, projections, and external effects:

1. List each fact the domain accepts as already happened, the action or policy that triggered it,
   and the actor allowed to attempt it.
2. Cluster facts by the stable identity that must commit them atomically; keep independent
   lifecycles and other owners' decisions separate.
3. Add refusals, exact retries, conflicting operation IDs, pending/unknown states, and the
   terminal state or rollover that bounds replay.
4. Convert the timeline into a transition table: starting state, attempted action, owner,
   authoritative fact or refusal, next state, and caller-visible result.

Keep advisory preflight reads out of the fact stream and require authoritative choreography when
completion depends on another owner.

## Name the fact

| Do | Do not |
| --- | --- |
| Use business past tense in PascalCase: `AccountOpened`, `TransactionPosted`, `ShipmentCancellationRejected`. | Use present-tense intent or commands: `PostFundsRequested`, `CancelShipment`, `UpdateAccount`. |
| Name the completed, authoritative fact: `ReservationAccepted`, `InventoryReservationRefused`, `ShipmentSubmitted`. | Name a guess, policy, notification, projection, or effect request: `LikelyInStock`, `ShouldNotifyCustomer`, `SendEmailRequested`. |
| Use domain language and a stable feature-local identity: `TransactionPosted`, `LoanApplicationApproved`. | Add module prefixes, CLR implementation terms, numeric suffixes, or transport names: `CoreTransactionPosted2`, `ShipmentEventJson`. |
| Use two snake_case discriminator parts, `{feature}.{name}`, and an explicit positive schema version: `[Discriminator("transactions.transaction_posted", 1)]`. | Rename or reuse a logical discriminator for a different fact, or leave the version implicit. |

1. Name what committed, not how a caller asked for it or how a downstream system will process it.
2. Put each event in a feature-local Common contract namespace. Keep the payload in the
   event and leave stream identity, event identity, aggregate version, causation, actor,
   execution, and timestamps in `DomainEventMetadata`.
3. Declare `DomainEvent`, a stable `[Discriminator("{feature}.{name}", version)]`, and an
   explicit positive schema version. Use two snake_case discriminator parts. Keep the logical
   name stable when moving source folders or renaming the CLR type; changing it is a new event.
4. Include the business terms needed to replay the owner and reconstruct downstream effects.
   Omit derived values the owner or consumers can establish from the stream. Prefer stable
   domain IDs and immutable values over mutable state objects.

```csharp
[Discriminator("transactions.transaction_posted", 1)]
public sealed record TransactionPosted(Uuid AccountId, long AmountCents) : DomainEvent;

[Discriminator("shipping.shipment_cancellation_rejected", 1)]
public sealed record ShipmentCancellationRejected(Uuid CancellationId, string Reason) : DomainEvent;
```

Do not repeat `AggregateId`, `StreamId`, `EventId`, `AggregateVersion`, or `OccurredOn` in the
payload. Portia attaches `DomainEventMetadata` separately. Do not put credentials or other
transient request data in the event.

## Put state and retries in the payload

An event payload must record enough evidence to distinguish an exact replay from a conflicting
reuse of an operation identity.

- Carry the stable operation or effect ID that identifies the independent action when another
  request or delivery can repeat it.
- Carry the business terms that formed the decision, such as target, amount, grant, reason,
  accepted or refused participant outcome, or compensation instruction.
- Let the aggregate keep private derived state in `On<TEvent>` handlers. Consumers read only
  the event contract and metadata they need.
- Record an expected business refusal as an event fact when the owner completes the refusal.
  Keep the request outcome separate from the fact and from its delivery/reaction result.
- Use one event for one committed business fact. Separate independent lifecycles and
  independently committed actions rather than adding flags that combine unrelated decisions.

Use the event in the aggregate's replay path and in projector/reactor matches. Metadata is
available as `event.Metadata` after Portia attaches it. A projector or reactor must not rely on
payload-only fields that the metadata already supplies.

## Preserve schema evolution

Keep existing stored event names and versions readable. Adding a valid payload field may require
a new CLR shape or a schema version so historical JSON remains interpretable. Increasing the
version is the explicit wire evolution mechanism.

For JSON event payload evolution, register a complete chain of
`IJsonDomainEventUpcaster` implementations. An upcaster reads one logical event name and source
schema version and produces the next version's payload:

```csharp
using System.Text.Json.Nodes;

public sealed class WidgetNamedV1ToV2Upcaster : IJsonDomainEventUpcaster
{
    public string EventName => "widgets.widget_named";

    public int FromVersion => 1;

    public JsonObject Upcast(JsonObject payload) => new()
    {
        ["display_name"] = payload["name"]?.GetValue<string>()
    };
}
```

Upcasters transform business payload JSON only; they do not transform the event envelope or
`DomainEventMetadata`. Register them through DI. Portia validates that names and versions are
unique, complete, and resolvable at startup. Do not leave gaps or retain multiple upcasters
from one source version.

For a retired CLR event type that must remain readable, an explicitly registered old type can
coexist with the new type. Prefer a current upcaster chain and remove superseded contracts,
catalog entries, projectors, reactors, and tests together when a deployed format no longer
has historical compatibility requirements.

Do not use JSON upcasters to repair or infer a business decision. Reconstruct the fact from its
original payload and metadata or use an explicit corrective event for new business outcomes.

## Audit events

Use an audit event only for a recorded fact that is not a state-changing aggregate decision.
Set it through the aggregate's audit path and keep `IsAudit = true` in metadata. Audit events
must be replayable and observable like other domain events, but must not be mistaken for a
transition in the aggregate's business state.

## Examples

`TransactionPosted(AccountId, AmountCents)` is a completed fact; metadata supplies its stream,
event, actor, and causation. Replay compares its persisted terms without appending again.
`UpdateAccount(NewBalance, Status)` instead copies mutable state and combines independent
decisions. `BalanceChanged(Balance, Metadata)` duplicates derived state and envelope metadata.
`NotifyCustomer` describes an effect; keep delivery in a reactor and commit a separate durable
outcome only when an owner accepts that fact.

## Evidence to produce

- Exercise the aggregate's public command path and assert the exact event payload and metadata
  needed to prove success or refusal. Assert replay emits no duplicate fact and conflicting
  reuse of the operation ID records a conflict.
- Add the event to the smallest aggregate scenario. Verify `On<TEvent>` restores all private
  state needed for the next decision and does not derive state from a read model or service.
- Exercise every new or changed event through the projector/reactor that consumes it. Verify
  source ordering, correlation/causation, replay, and checkpoint behavior.
- Seed historical bytes or an older schema version for a schema evolution test. Verify the
  upcaster chain, current type resolution, and that each intermediate version advances exactly once.
- Assert an unknown or unresolved stored event fails explicitly rather than silently treating
  it as an empty or unrelated fact.
