---
name: portia-command-design
description: Design or review what a caller asks a Portia owner to decide. Use for command names, payloads, authorizers, guards, expected revisions, operation identity, and caller-visible outcomes.
license: Apache-2.0
---

# Design Portia commands

Trace the existing command, authorization, handler, aggregate, and tests. Identify the business
action, the invariant checked in one write, the owning stream, and the fact that proves the outcome.
When fixing a retry, inspect both the event payload and its metadata for recorded terms and actor.
Reuse that evidence and keep the existing request and persisted event contracts for the repair
when they already record what the decision needs.

Use the [aggregate-design skill](../portia-aggregate-design/SKILL.md) for the invariant and
stream, the [event-design skill](../portia-event-design/SKILL.md) for committed facts, and the
[request-authorization skill](../portia-request-authorization/SKILL.md) for actor and resource access,
and the [test-authoring skill](../portia-test-authoring/SKILL.md) for replay and public-dispatch cases.

## Completion criteria

The command contract is complete when the caller action, authoritative owner, operation identity,
authorization rule, and exact-retry, conflict, refusal, and unknown-commit outcomes are explicit.
Leave aggregate boundary, event schema, and access implementation to their owning skills.

## Name the command

| Do | Do not |
| --- | --- |
| Use an imperative PascalCase action that names the business decision: `CancelShipment`, `PostFunds`, `OpenAccount`. | Use CRUD or infrastructure names: `UpdateShipment`, `SaveAccount`, `ProcessRequest`. |
| Give independently committed actions distinct names and identities: `CancelShipment`, `SubmitShipment`, `ReturnShipment`. | Use one `UpdateShipmentStatus` command for unrelated lifecycle transitions. |
| Name the resource only when it disambiguates the action or matches established domain language: `ApproveLoanApplication`. | Add module prefixes, implementation terms, or caller-specific suffixes: `ShippingCancelShipmentRequest`, `CancelShipmentApiV2`. |
| Keep the established request name, discriminator, and operation semantics when repairing retry behavior. | Rename a published contract merely to improve wording or add compatibility aliases. |

Use two snake_case discriminator parts, `{feature}.{action}`, and an explicit positive schema
version, such as `[Discriminator("shipping.cancel_shipment", 1)]`. Avoid module prefixes,
plural resource names, numeric contract suffixes, and names that expose an HTTP route or
database operation. An exact retry keeps the command's stable operation identity; changing the
action or its persisted intent requires a new command or a new operation identity.

## Define the request contract

1. Name the action the caller asks the owner to take, such as `CancelShipment`. Give independently
   committed actions their own commands and identities. When another owner controls a required
   condition, commit a pending state and require its committed outcome before completion.
2. Put the target identity and caller-chosen terms in the request. Take the actor from the
   authenticated execution context and current state from the owning stream. Include an expected
   revision when the action depends on the version the caller saw.
3. Use `IIdentifiedRequest.RequestId` to carry a stable, nonempty business operation ID through
   Portia's request metadata. Reuse an existing domain ID if it identifies that one operation.
   Give each new action on a reusable target its own ID. Portia validates and propagates the
   identity. The owning application decision matches the authorized intent to committed facts
   and decides what a replay returns. Use `IRequest<TOutcome>` when the caller needs the recorded
   decision to continue, including a committed business refusal.
4. Return what the command established, such as a committed decision or a pending workflow ID.
   Use a query for evolving state. Report workflow completion only after the required committed
   outcomes are known.

```csharp
[Discriminator("accounts.deposit_funds", 1)]
public sealed record DepositFunds(Uuid DepositId, Uuid AccountId, long AmountCents)
    : IRequest<DepositOutcome>, IIdentifiedRequest, IAuthenticatedRequest
{
    public Uuid RequestId => DepositId;
}
```

Choose who may invoke the request and which entry points expose it. With `RequireRequestActors()`,
declare one actor marker. Use `IAuthenticatedRequest` for an attributable actor, `ISystemRequest`
for an attributable system actor only, and `IPublicRequest` for an intentionally public intent.
Apply the application's resource permissions and any required signed-link checks separately.
Use `RequireAuthorization()` when the application needs a fail-closed default, with explicit
`AllowAnonymous` exceptions where intended. Register internal owner operations with the request bus
and expose only the entry points the application intends callers to use.

## Put each check in its owner

| Question | Portia component |
| --- | --- |
| May this actor attempt this action on this tenant and resource? | Use `IRequestAuthorizer<TRequest>` and the authenticated actor from the context. That decision must also run for retries. |
| Can this authorized request proceed given surrounding state? | Use `IRequestGuard<TRequest>` for a preflight that can safely short-circuit the handler. For example, reject requests to a tenant this feature does not serve. |
| Does this request match a committed operation, or can the owner commit a new decision? | Use the handler and the owning aggregate. The aggregate checks the invariant against its committed state. |

Authorization runs before guards. A guard is advisory for business invariants and can return
before the handler checks for replay. Keep mutable business preflight in the handler when a
committed retry must still recover its result after surrounding state changes.

Each execution of a command handler can save its owning aggregate at most once. A single save can
record several events. Branches and switch arms can have separate save sites when an execution
can reach only one of them. Cross-feature aggregate reads through `IAggregateReader` and read-model
queries are valid advisory preflight. Dispatch another feature's owning command at the entry point
when it owns the entire operation. When a workflow joins multiple decisions, commit the first
owner's intent and use a reactor to obtain the participant's committed decision. Keep the operation
pending until the required outcomes are durable. A save inside a helper counts on the command's
execution path.

## Evaluate the request in this order

| Check | Result |
| --- | --- |
| Authorize the actor for the requested action, tenant, and resource. | Deny access before revealing any recorded outcome. Authorize retries too. |
| Look for the operation ID in the owner's committed facts. | If the original actor and intent match, return the recorded outcome with no new append. If they differ, return conflict. Compare an expected revision that formed part of the original intent with the recorded terms. |
| For a new operation, gather advisory preflight and evaluate on the hydrated owner through `IAggregateExecutor`. | Recheck whether that ID committed while preflight ran before applying a pause, shortfall, or current-revision check. If the ID is still new, check the expected revision and the owning invariant before committing. |
| If the append outcome is unknown, reconcile the same operation ID. | Return a confirmed outcome from committed evidence or leave it unresolved. |

Put the final identity check in the same `IAggregateExecutor` decision that decides whether to
append. A preflight refusal applies only if that hydrated owner still has no outcome for this ID.

## Fan out scheduled work

Use a scheduled reconciliation command to find a bounded page of due work. When records can
finish independently, enqueue a typed command per owner using a stable operation ID derived from
the target and its due window. The queue worker runs the owner's authorization and decision. The
owner checks whether it is still due and confirms exact replays. Keep unfinished work discoverable
until the owner records a terminal outcome. [Scheduled fan-out recipe](../../docs/agent-recipes.md#fan-out-scheduled-commands)

When a caller needs a batch outcome, commit the intent in a bounded run or page aggregate. Let a
reactor dispatch the participant commands with stable child IDs. Keep the batch pending until the
required committed outcomes arrive, and define how a refusal resolves the batch. Fitz firings can
be missed and queue acceptance is best effort across crashes. Recover required work from its
durable intent or due state. [Schedule delivery and recovery](../../docs/fitz.md#schedule-declared-work)

## Example — post one deposit

`DepositFunds` carries the domain deposit ID in `RequestId`, serialized as `deposit_id`. The handler
uses it to select the transaction stream within the tenant. The transaction owns its intent and
terminal posting outcome. The bounded balance period owns the acceptance or refusal of the posting.
The account stream supplies the committed opening and ownership. An exact retry with the same
deposit ID, account, amount, and actor confirms the recorded outcome or resumes pending settlement.
A different amount under that ID conflicts. A pause can block a new deposit while an authorized
exact retry confirms an existing one. If a concurrent retry commits during denied preflight,
the hydrated decision still consults the committed operation first.

Accounts is a deliberate replayable workflow with multiple commits. For the default handoff recipe,
follow the [Order and Inventory example](../../docs/validation-authority.md#run-the-order-and-inventory-workflow).
Order commits the placement as pending. A reactor asks Inventory to reserve and then passes the
committed decision back to Order. An advisory check can pass before Inventory refuses. Replaying
the same reservation identity recovers the existing outcome after a lost reply.

## Bad example — replace account state

`UpdateAccount(AccountId, NewBalance, Status, SkipValidation)` makes a caller-computed balance
authoritative and combines posting with a status transition. Two callers can read the same balance
and overwrite each other's deposits. Give posting and the named status transition their own contracts
when their lifecycles and rules are independent.

`ChangeShipmentStatus(ShipmentId, Status, Reason)` with only `Canceled` accepted obscures the
caller intent and its rules. Use `CancelShipment(ShipmentId, Reason, CancellationId)` when the
operation calls for a stable cancellation identity. Check the existing wire contract before
replacing a published request.

## Evidence to produce

- Use the request bus to exercise the accepted request, refusal, exact retry, and conflicting reuse
  of the operation ID. Assert the caller's result and the facts that committed. Exercise denied
  access when the request changes which tenant, resource, or actor can act. If adding a guard,
  prove a denied actor never reaches it and a guard failure skips the handler. If admission can change
  or race with a commit, test the same ID committing during a denied preflight.
- For a retry repair on an existing operation, verify that a fact written before the change still
  supplies the evidence needed to confirm the retry.
- For scheduled fan-out, miss one firing, interrupt a page after some children commit, and lose a
  child's reply. Assert that the next pass recovers outstanding work and exact retries add no facts.
- Report the owner, the committed evidence, and the caller's result after a refusal or lost reply.
