---
name: portia-validation-authority
description: Design or review validation that crosses aggregates or external participants. Use for advisory reads, authoritative outcomes, pending states, refusals, compensation, and intervention.
license: Apache-2.0
---

# Establish validation authority

An aggregate guarantees only invariants it can enforce within one atomic consistency boundary.
An observation from another aggregate, projection, or external system is advisory. It may reject
predictable failures early, but successful evidence cannot replace an authoritative outcome.

Use the [aggregate-design skill](../portia-aggregate-design/SKILL.md) to identify the owners,
the [reactor-design skill](../portia-reactor-design/SKILL.md) for choreography and replay, and
the [test-authoring skill](../portia-test-authoring/SKILL.md) for race and lost-reply evidence.

## Completion criteria

Each cross-owner assumption is complete only when its owner, advisory check, participant command,
matching committed outcome, pending or unknown state, explicit resolution, and replay identity are
defined. Successful advisory evidence alone never completes the operation.

## Three validation roles

| Role | Responsibility | Guarantee |
| --- | --- | --- |
| Local validation | The owner enforces its own rules during hydration and one commit. | Invariants inside that aggregate's atomic stream only. |
| Advisory validation | A read, projection, or external lookup rejects obviously invalid work early. | A useful observation that can become stale before commit. |
| Outcome validation | Choreography obtains and consumes a participant's committed acceptance or rejection. | Authoritative confirmation or refusal of a cross-owner assumption. |

A projection, freshly loaded aggregate, or external lookup cannot make a parent operation
complete. Authority comes from the participant's atomic decision and committed outcome.

## Place validation in the owner

1. Start with the local invariant and name the owner that can commit it. Put state-changing
   business validation in that aggregate, not in a guard or projection.
2. Put proactive checks in the narrowest preflight that can safely reject predictable failures.
   A handler may read another aggregate through `IAggregateReader` or consult a read model.
   Recheck identity and hydrate the authoritative owner before the final append.
3. When work depends on another owner's condition, record pending state and send a typed
   participant command under a stable business operation or effect identity.
4. Match the returned committed outcome to the exact operation, target, and terms. Confirm,
   reject, compensate, or flag intervention only after that matching outcome is durable.
5. Preserve pending and unknown states until resolution. A timeout or missing reply is not
   evidence that the participant accepted or refused.

## Resolve every outcome

| Outcome | Required resolution |
| --- | --- |
| Participant accepted or replay confirms the same acceptance. | Commit the parent confirmation and complete only after that write succeeds. |
| Participant refused durably. | Commit rejection, compensation, or intervention as the business rule requires. |
| Reply lost or required write unknown. | Reconcile with the same identity; keep the parent pending. |
| Receiver cannot confirm or deduplicate an external effect. | Preserve unknown state and flag intervention instead of retrying blindly. |

| Resolution | Use when |
| --- | --- |
| Reject | The operation has no completed effect that requires reversal. Record the owner's explicit refusal. |
| Compensate | Completed effects must be reversed or superseded. Send explicit participant commands and consume their outcomes. |
| Intervene | Automatic resolution is unavailable or exhausted. Preserve a visible intervention state and bound further attempts. |

Do not advance a reactor checkpoint when required work remains incomplete. Processing success
is separate from business success: an authoritative refusal can be processed successfully once
the required parent outcome commits.

## Good example — stock reservation

An order can use a caught-up stock read to avoid predictable placement. It records placement
as pending because the read is advisory. A reactor sends `ReserveInventory` with the placement
and stock-unit identities. The unit atomically commits `ReservationAccepted` or
`InventoryReservationRefused`.

The order consumes the matching committed outcome. Acceptance commits `OrderConfirmed`;
refusal commits `OrderRejected`. Replay with the same identity recovers the same decision.
If the reply is lost after acceptance or refusal, the order stays pending until the outcome
is reconciled and its own transition commits.

```csharp
public Result ApplyReservationOutcome(Uuid reservationId, ReservationOutcome outcome)
{
    if (_status is OrderStatus.Confirmed or OrderStatus.Rejected)
        return _reservationId == reservationId ? Result.Success : Result.Failure(RequestError.Conflict("Stale reservation."));

    if (_reservationId != reservationId)
        return Result.Failure(RequestError.Conflict("Reservation identity mismatch."));

    RaiseEvent(outcome.Accepted
        ? new OrderConfirmed(reservationId)
        : new OrderRejected(reservationId, outcome.Reason!));
    return Result.Success;
}
```

## Bad example — advisory read means confirmed

An order reads sufficient stock, then immediately commits `OrderConfirmed`. Another order
may reserve the unit before this command commits. Keep the order pending and obtain the
stock unit's committed reservation or refusal through the replay-safe choreography.

## Evidence to produce

- Exercise an advisory check that passes and a participant that later refuses. Assert the
  parent remains pending, records the refusal once, and never completes on the advisory read.
- Interrupt after the participant commits and before the parent resolves. Reconcile replay
  under the original identity and assert one parent transition.
- Exercise exact retry, conflicting reuse, reordered delivery, unknown reply, failed
  compensation, and intervention. Assert terminal states require authoritative outcomes.
- Distinguish processing failures from business outcomes. A refusal is a successful reaction
  only after the parent or compensation outcome commits.
