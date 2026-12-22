# Build a business application you can trust

An account has one recorded owner. A deposit requires an opened account, an authorized caller,
and a valid amount. Each transaction ID posts at most once. The account balance catches up
after a worker outage. The [Accounts quickstart](../example/quickstart/README.md) makes those
promises executable with Fitz, a generated HTTP API, and a worker.

## 1. Make the rule executable

Start by naming the action, which identity owns it, and the fact that proves it happened.
`Account` owns opening and records `AccountOpened`. The tenant, account, and statement period
own the running balance and decide whether a posting can apply. The tenant and transaction ID
own the posting intent and terminal outcome. Each decision has a bounded history at its own
commit boundary. [Model a decision in your application](aggregates.md#model-the-decision)

Install the .NET 11 SDK and [configure package access](#configure-package-access). From the
repository root, run the Accounts rule tests.

```sh
dotnet test --project example/test/Acme.Accounts.Core.Tests -c Release
```

Find `ShouldRejectZeroPostingGivenNewTransaction` in the [feature tests]. [Transaction.Post]
rejects a zero posting and leaves the transaction stream empty. To change the amount limit,
write tests for the boundary and the first invalid value, then change the aggregate rule.

## 2. Follow one deposit through the application

| Business question | Where the answer comes from |
| --- | --- |
| May this caller operate the account? | The request pipeline checks the tenant and account grant before invoking the handler. |
| Does the account exist? | The posting handler reads the committed account opening. |
| Can a new transaction post now? | The handler checks the application's write pause. An exact retry can confirm a posting that already committed. |
| What proves the deposit happened? | The period ledger commits acceptance and the transaction records `TransactionPosted`. |
| What balance should callers see? | The projector adds committed credits and subtracts committed debits at its checkpoint. |

The [HTTP entry point] and tests dispatch the same [deposit handler]. `Account` records
ownership once. Each `Transaction` records one intent and at most one terminal outcome. If a
response is lost, repeat the original deposit ID, account, amount, and actor. The caller can also
read its status. A pending intent stays pending until the period ledger's outcome can be confirmed.
The worker's reconciliation reactor handles pending intents using the same transaction identity.
[Aggregate decisions](aggregates.md) · [Posting implementation]

Run `ShouldKeepAccountHistoryBoundedGivenMultiplePostings` in the [feature tests]. Distinct
deposits leave one opening on the account stream and separate intents and outcomes on each
transaction stream. A period holds at most 32 decisions. Its closing balance opens the next
period so the history behind each replay stays bounded.

## 3. See the read side catch up

Run the [deposit demo](../example/quickstart/README.md) or run the functional test with Docker.

```sh
dotnet test --project example/test/Acme.Accounts.Functional.Tests -c Release \
  --filter-method '*ShouldSettlePendingPostingGivenQuickstartWorkerStarts'
```

[Shared Accounts setup] binds the Fitz projection store to the write and query ports and gives
the balance projector its `CheckpointIdentity`. The store commits rows and progress in one
transaction. Only the worker calls `AddWorkers()`.

The deposit commits while the worker is stopped. The balance endpoint can serve the last
verified balance, and the restarted worker commits the new balance and checkpoint together.
Read the posting status to confirm a particular transaction. The projection's freshness describes
the whole selected stream pattern and can be behind because of a pending event for another account.
The [qualification application](../example/README.md) runs the provider matrix and shows how
to replay a candidate generation. [Host tests] ·
[Advisory freshness](projectors-and-reactors.md#observe-freshness-for-an-advisory-read)

## 4. Use a balance for advisory validation

A new withdrawal needs a caught-up balance. An unconfirmed projection returns retryable
`503`. A caught-up balance showing a shortfall returns `409`. Two withdrawals can both see
a sufficient balance. The period ledger still decides each withdrawal under the same atomic
balance invariant. If the first leaves insufficient funds, the second records a refusal and
returns `409` on the original call and exact retries. [Withdrawal handler] · [Withdrawal race]

For a rule that forbids a shortfall, the owner of the resource must commit its acceptance or
refusal before the calling workflow can resolve. Run the order example to see the same
workflow confirm after a committed reservation, reject after a stock race, and stay pending
after a lost reply until replay recovers the decision. [Run the reservation workflow](validation-authority.md#run-the-order-and-inventory-workflow)

## 5. Prepare the feature for real traffic and failure

Measure the command, query, and time from commit to a visible balance under representative
load. When an operation is interrupted, recover from authoritative progress and reuse its
business and effect identities. Check recovery through the entry point a caller uses.
[Performance and scaling](performance-and-scaling.md) · [Operations](operations.md) · [Request identities](request-identities.md)

## 6. Bootstrap on startup

In the [qualification application](../example/README.md), set `Accounts__BootstrapAccountId` on
the Worker to open a system-owned account through the
same `OpenAccount` command. Set it on the API to include that opening and its verified
projection in readiness. A reassigned worker can retry with the same account ID and system actor.
An account owned by another actor results in a conflict that an operator can investigate.
[Startup test](../example/test/Acme.Accounts.Functional.Tests/AccountBootstrapHostTests.cs) · [Bootstrap recipe](agent-recipes.md#run-startup-business-logic)

For your application, use [application setup](application-setup.md) to compose the hosts
and [agent recipes](agent-recipes.md) to add a rule, projection, or workflow.

## Configure package access

The repository's [NuGet.Config](../NuGet.Config) maps `Cntryl.*` to the Cntryl GitHub
Packages feed. Reuse that mapping in a new application. Set `GITHUB_ACTOR` to your GitHub
username and `GITHUB_TOKEN` to a classic personal access token with `read:packages` before
restoring. In CI, use the workflow token if the repository has package read access.
[GitHub Packages credential setup](https://docs.github.com/en/packages/working-with-a-github-packages-registry/working-with-the-nuget-registry)

[feature tests]: ../example/test/Acme.Accounts.Core.Tests/AccountFeatureTests.cs
[Transaction.Post]: ../example/src/Acme.Accounts.Core/Features/Transactions/Aggregates/Transaction.cs
[HTTP entry point]: ../example/quickstart/Acme.Accounts.Quickstart/Program.cs
[deposit handler]: ../example/src/Acme.Accounts.Core/Features/Transactions/Handlers/DepositFundsHandler.cs
[Posting implementation]: ../example/src/Acme.Accounts.Core/Features/Transactions/Execution/TransactionPosting.cs
[Host tests]: ../example/test/Acme.Accounts.Functional.Tests/AccountHostTests.cs
[Withdrawal handler]: ../example/src/Acme.Accounts.Core/Features/Transactions/Handlers/WithdrawFundsHandler.cs
[Withdrawal race]: ../example/test/Acme.Accounts.Core.Tests/TransactionFeatureTests.cs
[Shared Accounts setup]: ../example/quickstart/Acme.Accounts.Quickstart/Program.cs
