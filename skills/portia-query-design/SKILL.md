---
name: portia-query-design
description: Design or review a Portia read-only request. Use for query handlers, authorizers, guards, read models, projection freshness, confirmed absence, pagination, and streamed change hints.
license: Apache-2.0
---

# Design Portia queries

Identify the caller's question, the tenant and resource they may read, and what the caller does
when the answer is delayed. Define an acceptable freshness window or the source evidence the query
requires before choosing its read port.

Use the [projector-design skill](../portia-projector-design/SKILL.md) for derived read models,
the [aggregate-design skill](../portia-aggregate-design/SKILL.md) to avoid treating hydration as
the read path, the [request-authorization skill](../portia-request-authorization/SKILL.md) for
tenant and resource access, and the [test-authoring skill](../portia-test-authoring/SKILL.md) for authorization,
absence, paging, and freshness cases.

## Completion criteria

The query contract is complete when success, confirmed absence, unconfirmed or lagged evidence,
denial, read failure, pagination, and any resume behavior have distinct caller-visible outcomes.

## Name the query

| Do | Do not |
| --- | --- |
| Use a PascalCase question that names the requested information: `GetAccount`, `ListAccountBalances`, `SearchOpenShipments`. | Describe execution or storage: `LoadAccount`, `FetchAccountRows`, `QueryAccountTable`, `AccountRepositoryCall`. |
| Use `Get` for one identified resource and `List` or `Search` for a scoped collection. Name the result noun clearly: `GetShipmentStatus`, `ListShipmentReceipts`. | Use `Retrieve`, `Read`, `Find`, or broad `GetData` unless those names are already established domain language. |
| Include the tenant or resource scope only when it is part of the public request contract or disambiguates separate views. | Add module prefixes, layer names, implementation suffixes, or numeric versions to request names. |
| Use two snake_case discriminator parts, `{feature}.{question}`, and an explicit positive schema version, such as `[Discriminator("accounts.get_account", 1)]`. | Generate names from routes, table names, projection generations, or method overloads. |

Name the information rather than its derivation or freshness mechanism. Keep a projected
directory view and a verified lookup distinct when callers need different promises, for example
`ListAccountBalances` versus `GetAccount`. Do not rename a query to hide a staleness, absence,
authorization, or read-model rebuild change. Preserve established wire names when repairing a
query; change the contract when the caller-visible meaning changes.

## Choose what the query reads

1. Declare the typed response with `IRequest<TResponse>` and mark the query with `IReadOnlyRequest`.
   Use `IRequestAuthorizer<TRequest>` to decide whether the actor may read the tenant and resource
   or visibility scope before protected content is loaded. Bind the read to that scope and authorize
   each page.
2. Use a feature-owned read-only port. For a list, summary, or repeated lookup derived from many
   facts, query a read model built by a projector. Name the query it serves and store the fields and
   source evidence that answer it. When the caller needs a particular committed fact, read and verify
   that record through the owning read port. Keep aggregate hydration in the owning write path.
3. For a paged response, define a stable order and carry the same scope and filters across pages.
   Validate that a continuation belongs to the current query using the application or provider's
   paging contract. Return the next cursor with the items so the caller can resume that query.

Use `IRequestGuard<TRequest>` only for a surrounding condition that can safely stop an authorized
query before the handler runs, such as verifying that this feature serves the requested tenant.
Keep resource access in a request or request-family authorizer, and assess freshness, visibility,
and absence of the requested row in the query and its repository using evidence from that read.

## Choose the response contract

| Caller needs | What the query can promise |
| --- | --- |
| The currently projected view. | Return the authorized rows that are available, within the documented staleness policy. Define what a missing row means for this view. Propagate model read failures and readiness errors. |
| A verified resource lookup. | Check the record-level evidence the lookup requires. Return the verified model, `RequestError.NotFound` when the source confirms absence, or retryable `RequestError.Unavailable` when required evidence is missing. |
| Visibility of a particular committed write. | Match the write to a row or applied marker that proves the result includes it, scoped to the same tenant, resource, and generation. The write receipt confirms the commit. The applied evidence confirms visibility. |

## Observe projection freshness when the policy needs it

When the caller needs a progress observation, use the worker's `CheckpointIdentity`. Bind it to
the request tenant for a tenant-scoped projection. Read the model, checkpoint, and committed source
evidence in one storage snapshot. Pass the repository's `Result<ProjectionSnapshot<T>>` to
`ProjectionFreshnessObserver.ObserveAsync`. The observer compares the captured checkpoint with
the selected source pattern at the time of the sample and propagates a repository read failure.

| Observation | What it establishes |
| --- | --- |
| `CaughtUp` | The selected projection had no pending work at the time of the sample. A later write can still arrive. |
| `Behind` | Work remains somewhere in the pattern. A pending count may be a lower bound and may include events for other records. |
| `Unknown` | The evidence could not establish progress. The call can still carry a captured model. |

A progress observation describes the source pattern at the captured checkpoint. Lag for another
resource can coexist with a verified row for this request.

A command that depends on a business invariant needs the owner's committed decision even after a
successful advisory read.

## Stream change hints to prompt an authorized read

Use a typed streamed request when the caller needs to know when to refresh. Send the authorized
resource ID, change kind, and continuation. The caller fetches the model through the normal
query. Treat notifications as wakeups and recover from the scoped source position after a missed
notification. The hint itself carries no claim about read-model freshness.

1. Scope subscriptions and catch-up to the narrowest source that can answer the request. If the
   relevant changes span broad source streams, build a scoped change model the client can query.
   Bound work per catch-up pass, including records inspected, hints held in memory, and elapsed time.
2. Check authorization at open and before every emitted hint, including a resync hint. While
   idle, recheck within the application's revocation window and close when access cannot be
   confirmed. Validate the continuation against the authorized scope and source.
3. Define how to refresh and resume when retention or replacement invalidates an authorized
   cursor. With an event reader, use its typed `InvalidEventCursorException` for that case.
   Surface other reader failures through the stream's failure contract and preserve cancellation.

For example, a shipment dashboard receives a shipment-changed hint and reloads the shipment
through its query. A bounded feed for shipments in the caller's scope avoids making a slow or
unavailable lookup for an unrelated shipment part of that subscriber's catch-up path.

## Good examples — an eventual directory and a verified balance

`ListAccountBalances` checks the directory role and tenant first, then reads a scoped page from
the active read model. An account whose opening has yet to project is absent from that page,
and a filter with no matches returns an empty page. An unavailable model still returns the store's
readiness error, such as during a versioned rebuild.

`GetAccount(Tenant, AccountId)` reads through `IAccountReadRepository` after the access check. The
repository verifies the projection's opening and latest applied posting against committed facts.
If a later deposit is waiting for the worker, the API can return the last verified balance. For an
account that has opened but has no verified balance yet, it returns retryable `503`. It returns
`404` when the evidence confirms absence and denies unauthorized callers before loading the balance.

Two accounts share one tenant projection. A pending deposit for account B makes the projection
`Behind` while the separately verified balance for account A can still be served.

If the caller needs confirmation that deposit D is included, require evidence for D in the
returned generation. A marker committed with the balance can record D's event identity. Return
the contract's pending or retryable outcome until the marker proves the balance includes D.

```csharp
public sealed record GetAccount(TenantId Tenant, Uuid AccountId)
    : IRequest<AccountReadModel>, IReadOnlyRequest;
```

## Bad example — claim authoritative absence from a missing projection row

A query maps every empty balance lookup to `404`. If account opening committed while the worker
was stopped, the caller is told the account does not exist. Check the required source evidence and
return the result for an unconfirmed model until projection catches up.

Two withdrawals can both observe a `CaughtUp` balance and sufficient funds before either posts.
When the business forbids overdrafts, require a committed reservation from the owner of the funds.

A change stream inspects the entire application's log for every subscriber and filters only when
it emits. Catch-up work grows with unrelated activity. Read from a scoped feed and bound each
catch-up pass.

## Evidence to produce

- Send the query through the real request pipeline as an allowed caller and as a denied caller.
  Verify tenant and resource scope, the returned model, and that denial short-circuits the protected
  read. When a guard is present, verify authorization runs first and guard failure skips the handler.
  For paging, test a valid continuation and a continuation with changed scope or filters.
- For an eventual view, assert the documented result before the row arrives and after the worker
  applies it. For a verified lookup, distinguish a usable model, confirmed absence, and an
  unconfirmed read.
  For pattern-level freshness, append an event for a different resource while the worker is paused.
  Assert the observation is `Behind` and the verified row still follows the query's policy. Resume
  the worker and verify the updated result. Exercise missing source evidence and assert `Unknown`.
  If the caller asks about one write, test the returned row before and after that write is applied.
- For a stream, test resume, unavailable source history, and revoked access during catch-up and
  while idle. Include a backlog of unrelated changes and prove the pass stays bounded and yields
  only authorized hints.
