# Build a business application you can trust

Start with a promise the application must keep. An account accepts a deposit only when it is open,
the amount is positive, and the balance stays within range. The caller must have access to that
account. If a worker is down when a deposit commits, the balance shown to the caller must catch up
when it comes back.

The [Accounts example] makes those promises in a small .NET 11 application. You can run the rule
tests without Docker, trace a real request, then watch the API and worker recover. If you are working
with a coding agent, give it the rule and a scenario that should fail. The [agent recipes] describe
what to change and what evidence to bring back.

## 1. Make the rule executable

Install the .NET 11 SDK and [configure package access](#configure-package-access). Run the Accounts
tests from the repository root.

```sh
dotnet test --project example/test/Portia.Accounts.Core.Tests/Portia.Accounts.Core.Tests.csproj -c Release
```

Read `ShouldKeepBalanceUnchangedGivenZeroDepositWhenDepositing` in the [feature tests]. It starts an
account at 500 cents, tries a zero deposit, and verifies a validation error, the same balance, and no
pending event. The rule is in [Account.Deposit]. It runs with the current account state even if a different
entry point dispatches the command.

Try a small change yourself. Choose a business limit on an individual deposit. Write a failing test
just above the limit and a successful test at the limit. Put the change beside the existing checks
in `Account.Deposit`. The rule applies to new decisions. Previously accepted deposits still apply
when the account is reconstructed.

## 2. Follow one deposit through the application

The [API] maps the HTTP request. The [shared Accounts composition] registers the command, the
account-access policy, the operational guard, and the projector. Its unit tests drive the same
composition through `ApplicationFixture.SendAsync`.

| Business question | Where the answer comes from |
| --- | --- |
| May this caller touch the account? | Tenant and account authorization runs before the handler. A denial stops dispatch. |
| May the application take deposits right now? | The handler supplies the pause setting. The account recognizes an accepted retry before deciding whether it can record a new deposit. |
| May this account accept this amount? | `Account.Deposit` decides using the account's authoritative state. |
| What proves the deposit happened? | The [command handler] uses the aggregate executor to commit `FundsDeposited` with an expected stream position. The command reports success after commit. |
| What should the balance endpoint show? | The [account projector] applies the committed fact to the balance model. The query reads that model after the worker catches up. |

The account is the consistency boundary. Two operations can read the same starting balance, but
only one can append at the expected position. The other receives a conflict and can reload before
deciding what to do. The application owns whether retrying that business operation is safe.
[Aggregate decisions](aggregates.md) · [Request pipeline](request-pipeline.md)

Repeating an open with the original starting balance returns the existing account even after later
deposits. Repeating it with a different starting balance returns a conflict. If a deposit response is
lost, retry with its original deposit ID. The account recognizes the committed deposit from the same
actor with the same amount and returns success without recording a second deposit.
[Feature tests]

## 3. See the read side catch up

Run the host tests with Docker available. They start the services they need.

```sh
dotnet test --project example/test/Portia.Accounts.Functional.Tests/Portia.Accounts.Functional.Tests.csproj -c Release
```

In `ShouldProjectDepositGivenWorkerRestart`, a deposit commits while the worker is stopped. The
balance endpoint reports that its projection is unavailable until the restarted worker catches up
from its saved checkpoint. The repository commits the updated balance and the
checkpoint together, so a recovered worker knows which facts it has already applied.
[Host tests]

Use the [Accounts example] to make the same requests by hand and inspect the traces. The
example's query reads the balance by key. Use the account command for decisions that require the
authoritative balance. Set a freshness target based on how soon a customer should see a deposit.
Measure command latency, query latency, and the time from a committed deposit to a visible balance
under representative load.
[Performance and scaling](performance-and-scaling.md)

## 4. Make a rule that spans two owners

Consider placing an order when inventory appears available. The order can record **pending**.
Inventory owns the stock and commits **reserved** or **refused** with a stable reservation ID.
The order consumes that decision and records its own confirmation or rejection. If the outcome is
missing, the operation remains pending while it is reconciled. A workflow with other committed
effects needs an explicit compensation or intervention path. [Validation authority]

Run the executable race from the repository root.

```sh
dotnet test --project test/Portia.Tests/Portia.Tests.csproj -c Release \
  --filter-method '*ShouldRecordAuthoritativeRejectionAsSuccessfulProcessingGivenAdvisoryRace'
```

The test makes the stock check pass and then lets a competing reservation win. The original order
is rejected exactly once even when the trigger replays. The worker successfully handles the
refusal and advances its checkpoint. The business operation ends in rejection. Those are two
different outcomes that the application can explain. [Reservation race]

## 5. Prepare the feature for real traffic and failure

Keep write transactions short and assign them to the owner that can enforce the rule. Batch
independent projection updates where the store can commit their progress atomically. Workers can
catch up separately from the API, and independent tenants can make progress in parallel. Use
observed throughput, tail latency, and projection lag to decide which limit or write path needs
attention. [Performance and scaling](performance-and-scaling.md)

For an interrupted operation, start from the last authoritative progress and the evidence of
what actually committed. Keep the business operation and effect IDs stable so replay can reconcile
the same outcomes. Decide who may approve a repair before you need one.
[Processor operations](operations.md) · [Request identities](request-identities.md)

Before you call the feature ready, be able to explain the rule, who enforces it, what the caller
sees, what committed, and how recovery proves the result. The [agent recipes] give the same questions
to a coding agent and identify the tests that should answer them.

## Reference for your own application

| Need | Guide |
| --- | --- |
| Package selection and shared API and worker setup | [Application setup](application-setup.md) and [project structure](project-structure.md) |
| Protected requests and preflight checks | [Request pipeline](request-pipeline.md) |
| HTTP bindings and client contracts | [HTTP endpoints](http.md) and [contract attributes](contract-attributes.md) |
| Read models, reactions, and backends | [Projectors and reactors](projectors-and-reactors.md) and [Cassie repositories](cassie-projections.md) |
| Test the real host with isolated services | [Integration testing](parallel-integration-testing.md) |

## Configure package access

The repository's [NuGet.Config](../NuGet.Config) maps `Cntryl.*` dependencies to the Cntryl
GitHub Packages feed. Use the same mapping in a new application. Set
`GITHUB_ACTOR` to your GitHub username and `GITHUB_TOKEN` to a classic personal access token with
`read:packages` before restoring. Store the token in your environment or secret store. For CI, use
the workflow token if the repository has package read access. Keep `Cntryl.Portia.*` packages on
the same version and rebuild the model and host projects together.
[GitHub Packages credential setup](https://docs.github.com/en/packages/working-with-a-github-packages-registry/working-with-the-nuget-registry)

[Accounts example]: ../example/README.md
[agent recipes]: agent-recipes.md
[feature tests]: ../example/test/Portia.Accounts.Core.Tests/AccountFeatureTests.cs
[Account.Deposit]: ../example/src/Portia.Accounts.Core/Accounts/Account.cs
[API]: ../example/src/Portia.Accounts.Api/Program.cs
[shared Accounts composition]: ../example/src/Portia.Accounts.Core/Accounts/AccountFeature.cs
[command handler]: ../example/src/Portia.Accounts.Core/Accounts/AccountRequests.cs
[account projector]: ../example/src/Portia.Accounts.Core/Accounts/AccountProjection.cs
[Host tests]: ../example/test/Portia.Accounts.Functional.Tests/AccountHostTests.cs
[Validation authority]: validation-authority.md
[Reservation race]: ../test/Portia.Tests/Operations/OperationalValidationAuthorityTests.cs
