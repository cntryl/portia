---
name: portia-reactor-design
description: Design or review a Portia reactor that calls an owning command or an external gateway. Use for committed-event triggers, cross-aggregate outcomes, idempotency, and lost-reply recovery.
license: Apache-2.0
---

# Design Portia reactors

Identify the committed trigger, each required effect, the owner of that effect, and the evidence
required before advancing the checkpoint. Register the workload in its owning feature with
`AddReactor<TReactor>(name, pattern)`. Give it a stable name and scope the pattern to its source streams.

## Choose the effect and its completion rule

1. Use a typed command for an aggregate decision. Send it with the event's `IReactorContext<TEvent>`
   so the request carries the system actor, correlation, and causation. Use an application gateway
   for an external effect that it owns, with the same replay and completion contract.
2. Reuse one effect identity across retries and recovery. Use `context.CreateEffectId` with a
   distinct stable name for each effect that has one triggering fact. When multiple delivery or
   reconciliation paths describe the same operation, give those paths the same business operation
   ID. Give the participant command and the parent completion command separate stable IDs. The
   receiver confirms a replay from its durable outcome or delivery record.
3. Treat preflight reads as advisory. Match the participant's committed result to the pending
   operation and use the following completion rules.

| Outcome | Reaction result |
| --- | --- |
| The participant accepted, or replay confirms the same accepted operation. | Record the required parent transition and return success after it commits. |
| The participant durably refused. | Record the parent rejection, compensation request, or intervention outcome. Report processing success after this reaction's required work commits. |
| The reply was lost, or a required participant or parent write failed. | Propagate the failure and leave the checkpoint at its last commit. Reconcile the same effect ID on replay. |
| The external effect may have happened, and the receiver can neither confirm it nor safely deduplicate a retry. | Leave the effect unresolved for intervention. |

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
  write still fails. Exercise the real receiving command to prove its replay behavior.
  [Reservation race and lost-reply tests](https://github.com/cntryl/portia/blob/main/test/Portia.Tests/Operations/OperationalValidationAuthorityTests.cs)
