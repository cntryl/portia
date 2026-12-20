# Processor operations primitives

Portia owns the processor's execution evidence, progress, ownership and safe replay. The
application owns the operator's approval policy and the resolution of a business outcome.
An optional operator application or package can build approvals and administrative endpoints
around the framework primitives. These are design decisions for the lean release.

| Keep in Portia | Move to the operator application or package |
| --- | --- |
| Observe registered workloads, committed checkpoints, source progress, current ownership, admission, retry, paused schemas, and durable fault evidence. | Incident dashboards, presentation of evidence, investigation workflows and external notifications. |
| Return a redacted, scoped candidate action tied to authoritative progress, generation, owner epoch, failed attempt, and source identities. | Approval and revocation records, approver separation, expiry policy, and HTTP/MCP endpoints that accept those decisions. |
| Accept a recovery action through a fail-closed authorization boundary. Claim it under the worker fence, recheck the expected state, and report durable resolution. | Decide whether an operator may request recovery, who needs to approve, and how to record and verify that approval. |
| Resume source reads, replay an uncommitted unit, and start a separately fenced rebuild when the store supports one. Retain evidence of indeterminate effects and progress. | Reconcile business operations, approve compensation, and handle effects outside the guarantees of the processing attempt. |

Every action identifies the exact processor, tenant scope, generation and checkpoint. A durable
command ID distinguishes a repeat from a competing action. Validate against current
source evidence and the actual owner when the worker claims and commits the action.
Reject missing policy, changed evidence, an obsolete generation, or a stale owner. An
operator credential never grants the downstream business permissions required by a handler.

Native projector progress remains in the model transaction. Advancing a checkpoint past
unapplied data would serve an incomplete read model. Rebuild through a store-supported
generation and carry forward only proven native progress. Reactors replay an uncommitted unit
with stable effect IDs while assigning a new execution ID. Record the source unit and attempt
before invoking handlers. Required journal unavailability blocks the part of execution that
needs that evidence. Confirm the authoritative checkpoint and receipt after a lost
acknowledgment before replaying. Unknown source, delivery, or business outcomes stay unknown
until a responsible participant confirms them.

For processor status, preserve the exact tenant and actor rules on shard-owner and durable
observation paths. An authorization denial is terminal. An unavailable owner can use the
authenticated durable fallback. Do not route administrative status through application
MCP discovery or an application request transport.

## Migration

Extract and qualify the fenced primitives first. Migrate Accounts, native and packed smoke
consumers, the Fitz provider and its operations condition tests with the same release that
retires the approval workflow from Portia's core surface. The public changes cover
`IPortiaOperations` approval, revocation, and execution workflow methods, the
`IOperationalAuthorizer` workflow permission model, approver settings, and the optional
`Portia.Operations.AspNetCore` admin endpoints and MCP tools. The new primitive control
surface still requires scoped operator authorization.

Before switching a deployment, quiesce repair claims and persist or export any approvals and
incident details the operator still requires. Reconcile running or indeterminate work against
native processor checkpoints and source evidence. Use a fenced, explicit cutover for a changed
journal format. The new reader rejects unsupported records. It must never start from an empty
checkpoint just because progress was held in the old format. The provider may carry forward
independently verified progress and evidence, or the deployment may choose a new rebuild and
reconcile effects explicitly. Unsupported format and migration failures keep processing closed
until the operator resolves them.

Keeping the existing workflow API over extracted internal primitives would preserve call
sites and approval behavior. It would also keep the operator product, endpoint policy, and
authorization model coupled to Portia's release cycle. Adopt the smaller core surface in
**001.000**, after equivalence tests for conflicting actions, cross-tenant authorization,
approval omission or revocation in the operator workflow, stale owners, replay, lost
acknowledgments, shutdown, and journal compatibility failure.
