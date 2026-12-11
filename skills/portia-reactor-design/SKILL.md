---
name: portia-reactor-design
description: Design or review a Portia reactor that calls an owning command or an external gateway. Use for event selection, shared checkpoints, cross-aggregate outcomes, idempotency, and lost-reply recovery.
license: Apache-2.0
---

# Design Portia reactors

Identify the committed trigger, each required effect, the owner of that effect, and the evidence
required before advancing the checkpoint. Register the workload in its owning feature with
`AddReactor<TReactor>(name, pattern)`. Give it a stable name and scope the pattern to its source streams.

## Choose which events share progress

Use one reactor when the effects belong to the same workflow, their committed events match one
source pattern, and they should stop and resume at the same checkpoint. Implement one
`IReactorHandler<TEvent>` per event type on the same class and register the class once. Use separate
reactor names and checkpoints when effects must progress or recover independently.

With single-event handlers, Portia awaits each matched handler in source order before advancing
the checkpoint for that event. Use each event's own context. A failed handler blocks later
events for this workload. If a later event must resolve a pending workflow, finish the current
event's required work, including recording pending state when that is the correct result, so
processing can reach the later event. Keep pending state in its durable owner.
When adding an event type to a deployed reactor, dispatch starts at the stored checkpoint.
If earlier events of that type also need handling, plan a replay with stable business operation
IDs for effects that may already have occurred.

Keep each event as a `DomainEvent` type with its own stable `[Discriminator(name, version)]`.
Portia's analyzer generates and registers the JSON metadata from those contracts.
[Multi-event dispatch and batching](https://github.com/cntryl/portia/blob/main/docs/projectors-and-reactors.md#reactions) ·
[Generated JSON metadata](https://github.com/cntryl/portia/blob/main/docs/native-aot.md)

## Choose the effect and its completion rule

1. Use a typed command for an aggregate decision or an external effect that shares authorization,
   business rules, or reconciliation with another entry point. Send it with the event's
   `IReactorContext<TEvent>` so the request carries the system actor, correlation, and causation.
   Use a direct application gateway when the effect belongs to this reaction, the feature permits
   the dependency, and the receiver supports replay through deduplication or reconciliation.
2. Reuse one effect identity across retries and recovery. Use `context.CreateEffectId` with a
   distinct stable name for each effect that has one triggering fact. When multiple delivery or
   reconciliation paths describe the same operation, give those paths the same business operation
   ID. Give the participant command and the parent completion command separate stable IDs. The
   receiver confirms a replay from its durable outcome or delivery record. Reconstruct each
   previously dispatched command's type, target, terms, and identity from the committed trigger
   or a recorded outcome, so an interrupted sequence resumes with the same intent. Put mutable
   inputs that form part of that intent in a durable decision before dispatch.
3. Treat preflight reads as advisory. Match the participant's committed result to the pending
   operation. Branch on a typed business outcome for acceptance, refusal, or an obsolete operation.
   Propagate an incomplete processing attempt as a failure and apply the following completion rules.

| Outcome | Reaction result |
| --- | --- |
| The participant accepted, or replay confirms the same accepted operation. | Record the required parent transition and return success after it commits. |
| The participant durably refused. | Record the parent rejection, compensation request, or intervention outcome. Report processing success after this reaction's required work commits. |
| The reply was lost, or a required participant or parent write failed. | Propagate the failure and leave the checkpoint at its last commit. Reconcile the same effect ID on replay. |
| The external effect may have happened, and the receiver can neither confirm it nor safely deduplicate a retry. | Preserve the unknown effect and flag it for intervention. Advance only if a durable intervention outcome completes the reaction's required work. |

## Good example — resolve the stock reservation

The workflow has already recorded `OrderPlaced` with the target stock unit. The reactor uses the
placement event ID for its one reservation and a separate effect ID to complete the order.

```csharp
var outcome = await requests.SendAsync(new ReserveInventory(context.Trigger.Inventory,
    context.Trigger.Metadata.EventId), context, ct);

if (!outcome.IsSuccess)
    return Result.Failure(outcome.Error);

return await requests.SendAsync(new CompleteOrderReservation(context.Trigger.Metadata.AggregateId,
    outcome.Value, context.CreateEffectId("complete-order-reservation")), context, ct);
```

A committed acceptance or refusal is a typed result. The order checks that it belongs to this
reservation and records confirmation or rejection. Replay can recover either outcome.

## Good example — recover a carrier submission after a lost reply

The shipment can be submitted by a reactor or an authorized operator. Both dispatch
`SubmitShipmentToCarrier` with the persisted submission ID and use the same request authorization
pipeline and handler. The handler owns the submission rules and recovery. When the carrier accepts
but its reply is lost, the submission stays pending and the reactor leaves its checkpoint at the
last commit. The handler reuses the same operation ID to recover the carrier's acceptance receipt
or to make a receiver-deduplicated retry.
The shipment records the matching acceptance before the reactor reports success. If the carrier
can neither confirm nor safely deduplicate, keep the submission unresolved and flag intervention.

A carrier workflow that handles submission before cancellation can share one tenant checkpoint
for `ShipmentReady` and `ShipmentCancellationRequested`. Each event carries the durable submission
ID. The cancellation event also carries its own operation ID. Both handlers await the owning
command using their own event context.

```csharp
[Discriminator("shipping.shipment_ready", 1)]
public sealed record ShipmentReady(Uuid SubmissionId) : DomainEvent;

[Discriminator("shipping.shipment_cancellation_requested", 1)]
public sealed record ShipmentCancellationRequested(Uuid SubmissionId, Uuid CancellationId) : DomainEvent;

public sealed class CarrierReactor(IRequestBus requests)
    : IReactorHandler<ShipmentReady>, IReactorHandler<ShipmentCancellationRequested>
{
    public ValueTask<Result> HandleAsync(IReactorContext<ShipmentReady> context, CancellationToken ct) =>
        requests.SendAsync(new SubmitShipmentToCarrier(context.Trigger.SubmissionId), context, ct);

    public ValueTask<Result> HandleAsync(
        IReactorContext<ShipmentCancellationRequested> context, CancellationToken ct) =>
        requests.SendAsync(new CancelCarrierSubmission(context.Trigger.SubmissionId,
            context.Trigger.CancellationId), context, ct);
}
```

Register it once with `AddReactor<CarrierReactor>("shipping.carrier", EventStreamPattern.ForTenant("shipments"))`.
Put both types of events in streams matched by that pattern. An unrelated receipt reactor can
keep its own checkpoint and continue if a carrier submission fails.

A delivery effect owned solely by the reaction can call its gateway directly when the receiver
offers the same replay and confirmation contract. For work that must survive a crash, Fitz queue
acceptance alone provides insufficient evidence of delivery.
[Reactor effect ownership](https://github.com/cntryl/portia/blob/main/docs/design-decisions.md#reactors-model-effects-not-only-commands) ·
[Fitz queue acceptance](https://github.com/cntryl/portia/blob/main/docs/design-decisions.md#fitz-queues-provide-best-effort-delivery-across-crashes)

## Bad example — send and advance

```csharp
await requests.SendAsync(new ReserveInventory(context.Trigger.Inventory, Uuid.CreateVersion4()), context, ct);
return Result.Success;
```

A retry creates a different reservation request. Reporting success discards the receiver's result
and allows the checkpoint to advance while the order still needs a decision.

## Evidence to produce

- Exercise a passed advisory check followed by a committed refusal. Assert the parent stays
  pending until resolution commits and records the correct terminal state afterward.
- Interrupt after the participant commits and before the parent resolves. Assert the checkpoint
  stays before the trigger. Replay with the same identity and assert one durable outcome and one
  parent transition. Include the case where the receiver returns a recorded refusal and the parent
  write still fails. For multiple effects, interrupt between steps and compare the replayed command
  sequence, including type, target, terms, and operation ID. Exercise the real receiving command
  to prove its replay behavior.
  [Reservation race and lost-reply tests](https://github.com/cntryl/portia/blob/main/test/Portia.Tests/Operations/OperationalValidationAuthorityTests.cs)
- For an external effect, lose the reply after receiver acceptance. Verify recovery under the
  original identity and completion only after the required outcome is durable. If the receiver
  cannot reconcile or deduplicate, verify that the effect stays unknown and is flagged for
  intervention without another delivery attempt.
- For a shared reactor, commit both event types in source order. Verify each handler gets its
  own event and causation. Fail the first handler once and assert that the second waits, then
  resume from the checkpoint and verify both dispatch in order.
  [Mixed event dispatch test](https://github.com/cntryl/portia/blob/main/test/Portia.Tests/Reactions/ReactorRunnerTests.cs#L15)
