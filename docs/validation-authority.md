# Validation authority

Portia allows cross-aggregate reads for proactive validation. Their value is an earlier, clearer
response and less avoidable work. Their success cannot establish an invariant across independently
committed aggregate streams.

The same distinction applies to a Cassie projection, a directly loaded aggregate, and an external
system lookup: a fresh observation can become false before the consuming operation commits.
Authority comes from the participant's atomic decision and committed outcome.

## Three validation roles

| Role | Responsibility | Guarantee |
| --- | --- | --- |
| Local validation | The aggregate enforces its own rules during command processing and commit. | Only the invariants inside that aggregate's atomic consistency boundary. |
| Advisory validation | Cross-aggregate or external reads reject obviously invalid work early. | An observation that can improve efficiency and user experience. |
| Outcome validation | Choreography asks the owning participants to reserve, accept, or reject work and consumes their committed outcomes. | Authoritative confirmation or rejection of the cross-aggregate business assumptions. |

**A successful advisory check must never eliminate the need for authoritative outcome validation.**

Advisory reads may live in guards, handlers, or aggregate/application behavior as appropriate to
the feature. Their location does not make them authoritative. Preserve the ordinary aggregate
command, optimistic concurrency, authorization, and event-attribution boundaries.

## Order placement

An Order checks Inventory and observes sufficient stock. It may accept the placement into an
explicit pending state. The observation is useful even though Inventory can change before a
reservation is committed.

```mermaid
flowchart LR
    A[Advisory stock check] --> B[Order accepted pending reservation]
    B --> C[Inventory attempts authoritative reservation]
    C --> D[InventoryReserved]
    C --> E[InventoryReservationRejected]
    D --> F[Order confirms the reservation]
    E --> G[Reject compensate or require intervention]
```

Inventory enforces its capacity invariant atomically and commits either the reservation or an
explicit rejection outcome. The choreography consumes that fact and advances the Order through
its own authoritative command. Other requirements, such as payment authorization, also need their
own authoritative outcomes before the business operation can be called complete.

A timeout or missing response is an unknown outcome, rather than proof that the reservation failed.
Reconcile the recorded participant outcome using the stable business operation identity. Replayed
commands and events must preserve the same reservation/effect identity and tolerate duplicates.

## Run the Order and Inventory workflow

Give each step a durable trigger and one owner. The Order owns the placement and its lifecycle.
Each stock unit owns one reservation. In the runnable example, the `OrderPlaced` event ID
identifies the reservation across replays. Once a unit has a committed winner, that fact answers
every subsequent request for the unit. Replenishment adds a new unit with its own identity.

| Starting state | Action and owner | Committed fact and resulting state |
| --- | --- | --- |
| New order | The Order accepts placement after optional preflight. | `OrderPlaced` identifies the stock unit. The order is pending reservation. |
| Pending reservation | A reactor sends `ReserveInventory`. The unit selects a winner if it is still available. | `ReservationAccepted` records the winning reservation. The same committed fact proves refusal for a different reservation. |
| Pending reservation | The reactor passes the returned decision to `CompleteOrderReservation`. The Order matches the unit and reservation IDs. | `OrderConfirmed` for acceptance or `OrderRejected` for refusal. Each records the matching outcome. |
| Pending reservation after a lost reply | The reactor replays `ReserveInventory` with the same ID. The unit returns the committed winner. | The order stays pending until its own transition commits. |
| Confirmed or rejected order | The Order compares a repeated placement or completion with its recorded terms. | An exact replay succeeds with no new event. Conflicting terms return a conflict. |

Use `IIdentifiedRequest` to carry the stable command ID in a typed request and `SendAsync`
to inherit the system actor and event causation. A step's ID can be derived from the business
operation, participant, and action, or from `context.CreateEffectId` when a single source event defines the
step. Keep one identity across alternate delivery and reconciliation paths. Each owner recognizes
committed outcomes from its own state. Return a successful typed result carrying the participant's
committed decision, including an expected refusal. Record that refusal in the Order before advancing
processing. If a required write is unresolved, reconcile or retry with the same identity.

One unit records at most `StockOffered` and `ReservationAccepted`, even when many orders ask for
it. Each Order records at most its placement and terminal decision. The example's history test
sends distinct losing reservation requests and checks that the unit still has two events.

Run the example from the repository root with the [.NET SDK and package access](getting-started.md#configure-package-access).
The tests use in-memory persistence and the registered reactor and request handlers.

```sh
dotnet test --project test/Portia.Tests -c Release --filter-class '*OperationalValidationAuthorityTests'
```

Trace the confirm path, a competing reservation that wins after preflight, a mismatched outcome,
and recovery when a commit reply is lost. Build a status query by projecting the Order's committed
facts so the caller can see pending, confirmation, or rejection.
[Reservation workflow tests](../test/Portia.Tests/Operations/OperationalValidationAuthorityTests.cs) ·
[Reaction dispatch example](projectors-and-reactors.md#reactions)

## Explicit resolution

Every workflow that relies on cross-aggregate assumptions defines the consequences of failed
outcome validation:

- Reject the operation when it has no committed effects requiring reversal.
- Compensate completed effects through explicit participant commands and their outcomes.
- Flag the operation for intervention when automatic resolution is unavailable or exhausted.

Keep pending, compensation, unknown, and intervention states visible in the business model as
appropriate. A compensation request is not proof that compensation completed. Completion requires
the corresponding authoritative outcome.

## Processing failures and business outcomes

Framework retry policy answers whether an event's processing should be attempted again. It does
not decide whether the business operation succeeded or failed.

A reactor that receives `InventoryReservationRejected` can successfully process that fact by
issuing the appropriate Order rejection or compensation command. Once its required durable work
has succeeded, it returns `Result.Success`, allowing its checkpoint to advance. The business
operation can be rejected while processing that rejection succeeds.

Return a failed `Result`, or propagate an exception, when the reaction's required work remains
incomplete. Transient failures receive bounded retries; permanent failures stop the worker with
a diagnostic. Neither a retry nor a terminal worker fault substitutes for the workflow's required
business resolution. Application-owned reconciliation and intervention behavior must account for
unresolved operations.

Projectors turn committed outcomes into read models. Reactors and commands implement the
choreography; projection freshness and repeated advisory reads cannot replace participant decisions.

## Implementation and review

For each cross-aggregate business requirement, identify the local consistency boundaries, the
advisory observation, the participant command that obtains authority, and the events that confirm
or reject it. Define the parent operation's pending and terminal states and its rejection,
compensation, or intervention path.

Tests must include an advisory check that passes followed by a participant rejection, duplicate
and reordered deliveries where supported, retry/unknown-outcome recovery, and incomplete or failed
compensation. Verify that no successful advisory read alone can mark the business operation complete.
