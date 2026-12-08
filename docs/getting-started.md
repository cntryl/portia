# Build a business application you can trust

Start with a promise the application must keep. Account opening records ownership. A deposit
requires an opened account, an authorized caller, and a valid amount. Each transaction ID posts
at most once. If a worker is down when a posting commits, the projected balance catches up when
the worker returns.

The [Accounts example] makes those promises in a small .NET 11 application. You can run the rule
tests without Docker, trace a real request, then watch the API and worker recover. If you are working
with a coding agent, give it the rule and a scenario that should fail. The [agent recipes] describe
what to change and what evidence to bring back.

## 1. Make the rule executable

Install the .NET 11 SDK and [configure package access](#configure-package-access). Run the Accounts
tests from the repository root.

```sh
dotnet test --project example/test/Acme.Accounts.Core.Tests/Acme.Accounts.Core.Tests.csproj -c Release
```

Read `ShouldRejectZeroPostingGivenNewTransaction` in the [feature tests]. The transaction rejects
a zero posting and leaves its stream empty. The rule lives in [Transaction.Post] and applies to
every entry point.

Try a small change yourself. Write tests for an amount exactly at the posting limit and an
amount above it. Keep the rule in `Transaction.Post`. Replay applies facts that already committed.

## 2. Follow one deposit through the application

The [API] maps the HTTP request. The [shared Accounts composition] selects the features and storage;
Core's [Accounts feature registration] registers authorization, the tenant guard, and the projector. The tests dispatch the same [deposit handler] through
`ApplicationFixture.SendAsync`.

| Business question | Where the answer comes from |
| --- | --- |
| May this caller operate the account? | Tenant and account authorization runs before the handler. A denial stops dispatch. |
| Does the account exist? | The posting handler reads its committed ownership record. |
| May the application post a new transaction right now? | Application policy checks the write pause. A replay confirms a posting that already committed. |
| What proves the deposit happened? | `Transaction` commits one `TransactionPosted` event at its expected stream position. |
| What balance should the caller see? | The [account projector] sums committed credits and debits at its checkpoint. |

`Account` records one ownership event. Each `Transaction` has its own identity and a stream with
at most one posting event. Full replay on command handling is bounded by those lifetimes. Two
attempts at the same posting ID contend for the same stream and replay checks the recorded terms.
[Aggregate decisions](aggregates.md) · [Transaction posting]

After a lost deposit response, retry with its original deposit ID, account, amount, and actor.
The recorded transaction answers the retry without posting again. [Feature tests]

## 3. See the read side catch up

Run the host tests with Docker available. They start the services they need.

```sh
dotnet test --project example/test/Acme.Accounts.Functional.Tests/Acme.Accounts.Functional.Tests.csproj -c Release
```

In `ShouldProjectDepositGivenWorkerRestart`, a deposit commits while the worker is stopped. The
balance endpoint serves the last verified projected balance. The restarted worker applies the
deposit from its saved checkpoint. The repository commits the updated balance and checkpoint
together, so a recovered worker knows which facts it has already applied.
[Host tests]

In `ShouldObserveWholeProjectionLagGivenAnotherAccountHasAnUnprojectedDeposit`, the ordinary GET
serves the unchanged account while `IAccountReadRepository.ReadWithFreshnessAsync(tenant, accountId, ct)` returns its
captured balance with `Behind`. The pending deposit belongs to the same tenant projection. After
the worker restarts, a new observation reports `CaughtUp`.
[Advisory reads](projectors-and-reactors.md#observe-freshness-for-an-advisory-read)

Use the [Accounts example] to make the same requests by hand and inspect the traces. The
example's query reads the balance by key. The withdrawal handler uses the same repository to read the
balance with freshness. The API and Worker select the same checkpoint name, event source, and generation
in shared setup. Set a freshness target based on how soon a customer should see a deposit.
Measure command latency, query latency, and the time from a committed deposit to a visible balance
under representative load.
[Performance and scaling](performance-and-scaling.md)

## 4. Use a balance for advisory validation

`WithdrawFunds` requires a caught-up balance before admitting a new debit. An unconfirmed
projection returns retryable `503`. A caught-up balance that shows a shortfall rejects the new
request before posting. [Projection preflight]

The ledger permits overdrafts. In the race test, two withdrawals see the same caught-up balance
and each commits to its own transaction stream. The projector applies both debit events and
displays the negative balance. Repeating either withdrawal confirms the original posting even if
the projection is now behind. [Transaction tests]

The [reservation race] shows the additional step for a business rule that forbids a shortfall.
Inventory owns capacity and commits the acceptance or refusal that the order consumes.
[Validation authority]

The Accounts admission test sends one command without an account grant and one for an unserved
tenant. Authorization or the tenant guard stops each command before its handler can execute an
aggregate. [Feature tests]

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

## 6. Bootstrap on startup

Set `Accounts__BootstrapAccountId` on the Accounts Worker to open one system-owned account
at startup. Set the same value on the API when it should declare that account as a readiness dependency.
The bootstrap handler dispatches the existing `OpenAccount` command through the regular request pipeline.

```csharp
portia.AddBootstrap<OpenStartupAccount>($"accounts.open/{accountId}", WorkloadScope.PerTenant);
```

Implement `IBootstrapHandler` for startup work and register it alongside your reactors. Only hosts
that call `AddWorkers()` activate it. The fleet assigns bootstrap work alongside projectors and
reactors, and the worker runs each attempt in a fresh DI scope within the shared worker limit.
Losing the assignment cancels the attempt. Portia retries eligible transient failures up to
three total attempts. A terminal failure is logged for that assignment while other work continues.

A global handler gets one assignment for the fleet. Use `WorkloadScope.PerTenant` to run the handler
for each active tenant and inject `WorkloadContext` to get that tenant. The same registration works
with a fixed directory for one tenant or a directory that tracks many tenants.

A reassigned worker can run the handler again. Use the same account ID and system actor so the
account aggregate can confirm an existing opening. An opening owned by another actor produces a
conflict and leaves the assignment idle for operator investigation.

The API's `/healthz` returns 503 until the system-owned opening is committed and the account
projection can be confirmed against its source. `/livez` stays healthy while the worker does this work.
The Worker uses the same readiness check through `PortiaProbes`. See [host probes](application-setup.md#host-startup-and-probes).

[Accounts Worker composition](../example/src/Acme.Accounts.Host/AccountsApplication.cs) ·
[Accounts startup test](../example/test/Acme.Accounts.Functional.Tests/AccountBootstrapHostTests.cs)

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
[feature tests]: ../example/test/Acme.Accounts.Core.Tests/AccountFeatureTests.cs
[Transaction.Post]: ../example/src/Acme.Accounts.Core/Features/Transactions/Aggregates/Transaction.cs
[API]: ../example/src/Acme.Accounts.Host.Api/Program.cs
[shared Accounts composition]: ../example/src/Acme.Accounts.Host/AccountsApplication.cs
[Accounts feature registration]: ../example/src/Acme.Accounts.Core/Features/Accounts/AccountsPortiaExtensions.cs
[deposit handler]: ../example/src/Acme.Accounts.Core/Features/Transactions/Handlers/DepositFundsHandler.cs
[Projection preflight]: ../example/src/Acme.Accounts.Core/Features/Transactions/Handlers/WithdrawFundsHandler.cs
[Transaction posting]: ../example/src/Acme.Accounts.Core/Features/Transactions/Execution/TransactionPosting.cs
[Transaction tests]: ../example/test/Acme.Accounts.Core.Tests/TransactionFeatureTests.cs
[account projector]: ../example/src/Acme.Accounts.Core/Features/Accounts/Projectors/AccountProjector.cs
[Host tests]: ../example/test/Acme.Accounts.Functional.Tests/AccountHostTests.cs
[Validation authority]: validation-authority.md
[Reservation race]: ../test/Portia.Tests/Operations/OperationalValidationAuthorityTests.cs
