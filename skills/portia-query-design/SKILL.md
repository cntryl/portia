---
name: portia-query-design
description: Design or review a Portia read-only request. Use for query handlers, choosing a read model, interpreting projection freshness, confirming absence, and paged reads.
license: Apache-2.0
---

# Design Portia queries

Identify the caller's question, the tenant and resource they may read, and what the caller does
when the answer is delayed. Define an acceptable freshness window or the source evidence the query
requires before choosing its read port.

## Choose what the query reads

1. Declare the typed response with `IRequest<TResponse>` and mark the query with `IReadOnlyRequest`.
   Run the application's request authorizer before protected content is loaded. Bind the read to
   the authorized tenant and resource or visibility scope. Apply the same authorization to each page.
2. Use a feature-owned read-only port. For a list, summary, or repeated lookup derived from many
   facts, query a read model built by a projector. Name the query it serves and store the fields and
   source evidence that answer it. When the caller needs a particular committed fact, read and verify
   that record through the owning read port. Keep aggregate hydration in the owning write path.
3. For a paged response, define a stable order and carry the same scope and filters across pages.
   Validate that a continuation belongs to the current query using the application or provider's
   paging contract. Return the next cursor with the items so the caller can resume that query.

## Use projection freshness when progress matters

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

| What the query can prove | What to return |
| --- | --- |
| The row is verified and meets the caller's freshness policy. | Return the model, including during pattern lag when that policy permits it. |
| The resource is absent according to authoritative evidence. | Return `RequestError.NotFound`. |
| The resource exists without a verified row, or the required read evidence is unavailable. | Return retryable `RequestError.Unavailable`. |
| The caller needs to see a particular committed write. | Match that write to evidence that the returned row includes it, scoped to the same tenant, resource, and generation. A write receipt establishes the commit. A row or applied marker establishes visibility. |

A command that depends on a business invariant needs the owner's committed decision even after a
successful advisory read.

## Good example — return an authorized, verified account balance

`GetAccount(Tenant, AccountId)` reads through `IAccountReadRepository` after the access check. The
repository verifies the projection's opening and latest applied posting against committed facts.
If a later deposit is waiting for the worker, the API can return the last verified balance. For an
account that has opened but has no verified balance yet, it returns retryable `503`. It returns
`404` when the evidence confirms absence and denies unauthorized callers before loading the balance.

Two accounts share one tenant projection. A pending deposit for account B makes the projection
`Behind` while the separately verified balance for account A can still be served.

```csharp
public sealed record GetAccount(TenantId Tenant, Uuid AccountId)
    : IRequest<AccountReadModel>, IReadOnlyRequest;
```

## Bad example — treat a missing projection row as a missing account

A query maps every empty balance lookup to `404`. If account opening committed while the worker
was stopped, the caller is told the account does not exist. Check the required source evidence and
return the result for an unconfirmed model until projection catches up.

Two withdrawals can both observe a `CaughtUp` balance and sufficient funds before either posts.
When the business forbids overdrafts, require a committed reservation from the owner of the funds.

## Evidence to produce

- Send the query through the real request pipeline as an allowed caller and as a denied caller.
  Verify tenant and resource scope, the returned model, and that denial short-circuits the protected
  read. For paging, test a valid continuation and a continuation with changed scope or filters.
- Prove that the query distinguishes a usable model, confirmed absence, and an unconfirmed read.
  For pattern-level freshness, append an event for a different resource while the worker is paused.
  Assert the observation is `Behind` and the verified row still follows the query's policy. Resume
  the worker and verify the updated result. Exercise missing source evidence and assert `Unknown`.
  If the caller asks about one write, test the returned row before and after that write is applied.
  [Accounts query and worker tests](https://github.com/cntryl/portia/blob/main/example/test/Acme.Accounts.Functional.Tests/AccountHostTests.cs)
