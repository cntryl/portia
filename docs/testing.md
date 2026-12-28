# Testing applications

Start each test with the business promise, the owner of the decision, and the evidence a caller or
operator can observe. Choose the cheapest environment that can produce that evidence. Put the
business rule in one focused test and cover the same path at a higher level when a new boundary,
such as SQL or HTTP authentication, introduces a different failure mode. Portia's own suite proves
pipeline ordering, transaction and checkpoint mechanics, and redelivery. Application tests prove
what a caller can do, what commits, and how the business resolves failure.

Use the [copy-ready prompt](#prompt-for-a-coding-agent) to give a coding agent the same test design
and verification rules.

## Set up the test projects

Use xUnit v3 for each test project. Keep the projects in the application solution and mirror the
feature names across their test folders. Give each project only the production references and test
packages its cases need. The [Accounts solution](../example/Account.slnx) is a working example.

```text
test/
  Orders.Core.Tests/Reservations/ReserveInventoryTests.cs
  Orders.Integration.Tests/Reservations/InventoryRepositoryTests.cs
  Orders.Functional.Tests/Reservations/OrderApiTests.cs
```

| Project | Reference the application's | Add these test packages as needed |
| --- | --- | --- |
| `{App}.Core.Tests` | Core and the contracts it uses | `xunit.v3` and `Cntryl.Portia.Testing` for aggregate, request, projector, and reactor scenarios. Add `NSubstitute` when a narrow application dependency needs a scripted result or an interaction assertion. |
| `{App}.Integration.Tests` | Infrastructure and the feature composition used by the repository or processor | `xunit.v3` and `Cntryl.Portia.Testing.Fitz` or `Cntryl.Portia.Testing.Cassie` for the real provider being exercised. Use `Testcontainers` for a dependency your application provisions itself, such as PostgreSQL in Accounts. |
| `{App}.Functional.Tests` | The actual executable projects under test, such as API, Worker, or MCP host | `xunit.v3` and `Cntryl.Portia.Testing.Xunit` for host lifecycle. For ASP.NET Core, reference `Cntryl.Portia.Testing.Xunit.AspNetCore`, which brings in the host fixture and adds TestServer support. Add the relevant provider fixture packages. Add `Cntryl.Portia.Testing.Mcp` when exercising the MCP protocol with `McpScenario`. |

This guide follows Portia 0.20 and later. If your application uses published 0.19.0
packages, use the [testing guide at the v0.19.0 tag](https://github.com/cntryl/portia/blob/v0.19.0/docs/testing.md).
Keep Portia test packages aligned with the application version and
[configure package access](getting-started.md#configure-package-access) before restoring.
For a new .NET 11 test project using Microsoft.Testing.Platform, use the runner
settings from the [Accounts test project](../example/test/Acme.Accounts.Core.Tests/Acme.Accounts.Core.Tests.csproj).
Follow the repository's version management and test runner setup when adding to an existing suite.
Register the xUnit assembly fixtures you use and inject them into the test class. See
[provider setup and isolation](parallel-integration-testing.md).

Run the unit project during feature work. Run the integration and functional projects when their
dependencies are available. These commands exercise the three suites in Accounts.

```sh
dotnet test --project example/test/Acme.Accounts.Core.Tests/Acme.Accounts.Core.Tests.csproj -c Release
dotnet test --project example/test/Acme.Accounts.Integration.Tests/Acme.Accounts.Integration.Tests.csproj -c Release
dotnet test --project example/test/Acme.Accounts.Functional.Tests/Acme.Accounts.Functional.Tests.csproj -c Release
```

## The testing pyramid

Use the .NET names **unit tests**, **integration tests**, and **functional tests**. Portia runs
service-free component scenarios with the unit suite. Integration tests prove a real dependency;
functional tests exercise the application from the caller's perspective. See
[Microsoft's ASP.NET Core testing guide](https://learn.microsoft.com/en-us/dotnet/architecture/modern-web-apps-azure/test-asp-net-core-mvc-apps#kinds-of-automated-tests).

| Requirement | Design choice | Why it works |
| --- | --- | --- |
| Exercise business rules on every edit | Run unit and component tests without services. Use the real aggregate, Portia request pipeline, or processor runner with in-memory state and explicit substitutes at application ports. | The decision owner runs with deterministic inputs, so a failure points to an application rule or its composition. |
| Prove persistence behavior | Run integration tests against real Cassie or Fitz. Use a fresh Cassie database with the feature's registered schema and use isolated Fitz resources. Give host-free journeys the real provider they exercise. | The actual backend decides query results and transaction visibility. The test pays only for dependencies that can change the answer. |
| Prove the application is wired correctly | Run a small functional suite through the real API, Worker, or MCP entry points. Give cooperating hosts one isolated environment per test. | Routing, credential handling, provider configuration, and worker progress are observable through the application entry points. |

Organize the suites by dependency. A new application starts with `{App}.Core.Tests`. Add
`{App}.Integration.Tests` when a feature needs a real provider and `{App}.Functional.Tests` when a
caller-facing path needs proof. Mirror feature names and folders in each suite. Keep Docker fixtures
and host entry-point references out of the unit test project. Production code can reference provider
types even when its unit suite exercises only in-memory behavior. Reserve end-to-end tests for
journeys through a deployed system, including the network and deployment configuration they rely on.
The [Accounts solution](../example/Account.slnx) shows the three projects, and the
[Accounts README](../example/README.md#build-and-test) shows how to run them.

Use an explicit xUnit trait when several jobs run different provider cases from the same project.
For example, put `[Trait("Category", "CassieIntegration")]` on the classes that need a real Cassie
server and run them with `dotnet test --project <project> -- --filter-trait "Category=CassieIntegration"`
under Microsoft.Testing.Platform. Apply traits where the test chooses its resources. A
`PortiaXunitFixture` can run a host with in-memory state or with several providers, and a test can
use real Cassie, Fitz, or both without going through a fixture. Project references and explicit CI
filters make these lanes visible in review.

## Put the assertion with its owner

| What can fail | Where to prove it | What to assert |
| --- | --- | --- |
| A local business invariant | `AggregateScenario<TAggregate>` | The decision, state, and events or audits the application chooses to commit or discard. Rehydrate from committed history when interpreting that history is the behavior. |
| A request reaches the wrong decision or bypasses policy | `ApplicationFixture.SendAsync` | Use the feature's real registration and an explicit actor. Assert authorization, guard outcomes, the returned result, and any observable side effect the handler owns. |
| A fact produces the wrong read model | `ProjectorScenario` | Given the existing row and committed event, assert the derived data or the absence of a change. Use a real provider for application query and mutation semantics. |
| A reactor issues the wrong effect | `ReactorScenario` | Assert which effect the application requests for the triggering fact. Test the receiving owner's business behavior when the same operation is submitted again. |
| A native query or storage contract fails | An integration test with the relevant provider fixture or application-owned setup | Assert actual query semantics such as tenant filtering, ordering, and conflict behavior. Use the supplied conformance suite when implementing a new provider adapter. |
| A host exposes the wrong boundary behavior | `PortiaXunitFixture` and `StartWebHostAsync` or `StartHostAsync`, with `McpScenario` for MCP | Exercise real credentials when testing authentication. Check one representative success and failure for the boundary, and observe the business fact through the supported transport. |

Reuse the application's feature registration and schema callbacks. A focused query or projection
interface gives a test a substitute where it needs one. The real projection repository still owns
both writes and the checkpoint for its batch. Keep the real request bus when testing authorization,
guards, and handling. Give the test explicit fakes for external ports and time, and let the framework
own dispatch, execution, and checkpoints. See [project structure](project-structure.md) and
[provider and host fixtures](parallel-integration-testing.md).

### Check host composition before startup

Build each host's production registrations with `ValidateOnBuild` and `ValidateScopes` enabled.
This checks constructor dependency graphs at build time. Leave provider connections and schema
initialization in startup so the composition test can stop before `StartAsync`. Then read
`host.Services.GetServices<WorkloadRegistration>()` and assert the workload names the application
expects that host to run. A repository can resolve in the API while the workload that maintains
its rows is missing from the Worker.

When a registration supplies a factory, DI build validation cannot see dependencies resolved by
that factory. Resolve the affected service in a scope if its factory can run without a provider
connection. Use a host integration test when activation needs a live provider or when testing
startup, checkpoint bindings, and provider behavior. The
[Accounts composition tests](../example/test/Acme.Accounts.Integration.Tests/AccountCompositionTests.cs)
use the shared registration from both hosts and demonstrate how to identify an omitted repository
and how to check the Worker's projection selection.

### Choose a test double

Use **NSubstitute at a narrow application interface to script a response or observe an outgoing
effect**. A query port can return an account or a missing
row. A gateway can report a timeout. Configure the arguments that matter to the business rule, such
as tenant and account identity, and assert the request's result or recorded outcome. Use `Received`
or `DidNotReceive` when making or withholding an effect is itself the behavior. Assert an exact call
count only when the business contract requires it. [NSubstitute call assertions](https://nsubstitute.github.io/help/received-calls/)

Use Portia's own scenario helpers for framework behavior. `AggregateScenario` runs the real decision
owner. `ApplicationFixture` dispatches through the registered request bus. `ReactorScenario` already
scripts responses and records outgoing requests. Use a small stateful fake when several operations
need to observe the same state, such as a read model updated by several facts. Use real Cassie or
Fitz for query semantics, transaction rollback, durability, and provider delivery behavior.

Keep `NSubstitute` in the test project. Prefer application interfaces because class substitutes only
intercept overridable members. `NSubstitute.Analyzers.CSharp` can help detect misuse. Create a fresh
substitute per test so responses and recorded calls belong to that test. Functional tests can
substitute an external service at the application's gateway while exercising the real host,
authentication, and providers that the test is meant to prove. [NSubstitute setup](https://nsubstitute.github.io/help/getting-started/)

### Prove cross-owner decisions before adding hosts

Start with the workflow assembled in one process. Send real requests through the participants and
use `RunUntilIdleAsync` with in-memory events. Add real Cassie when the decision depends on its query
or transaction behavior. Use a controlled ordering to make an advisory check pass, then change the
participant's state before it attempts the authoritative operation.

For example, an order accepts placement as pending after an advisory inventory check. Another order
takes the last unit. Inventory records a reservation refusal, and the first order consumes that fact
and records the appropriate resolution. Assert the pending state before the participant acts, the
committed refusal, and the order's resulting state. If a repeated reservation request matters to the
business, send it twice to the receiving owner with the same operation ID and assert one recorded
decision. If a write has an unknown outcome, keep the operation
pending until reconciliation confirms the participant's decision. A durable business refusal can be
processed successfully. A failed reactor result leaves work incomplete and prevents checkpoint
advancement. [Validation authority](validation-authority.md) describes the full sequence.

Add a functional test when the question is whether separate entry points and their configured
providers carry that outcome. Use a processor fence for the source records it captures and assert
the final business fact separately, including any later events produced by the participants.

### Keep feedback fast

- Run the whole unit project as the ordinary local check. In CI, run unit, integration, and
  functional projects in parallel when they have independent resources. Keep targeted crash
  recovery, backup and restore, and load campaigns in dedicated jobs with their own acceptance criteria.
- Group independent hosted tests into separate xUnit classes. xUnit runs cases in one class
  serially and can overlap classes. The assembly fixtures bound concurrent environments and keep
  each test's resources isolated. Use a non-parallel collection for tests that observe process-wide
  state, such as the [Accounts read-cache metric](../example/test/Acme.Accounts.Functional.Tests/AccountReadCacheTests.cs).
- For a small isolated Fitz fleet, pass the same settings to every host. The
  [Accounts host setup](../example/test/Acme.Accounts.Functional.Tests/AccountHostTest.cs)
  uses `Fitz:ShardCount` of `4` and `Fitz:ReconciliationInterval` of `00:00:00.100` with
  `Fitz:ApplicationName`. This limits lease setup and shortens the two membership settling
  intervals. Use the deployment settings for tests of placement, takeover timing, or fleet capacity.
- Reuse the provider process while isolating test data. Initialize the production schema callbacks
  for the feature and its dependencies in each Cassie database. Exercise full application schema
  composition in a functional test. Allocate a dedicated service when the behavior changes server-wide
  state or tests restart and recovery.
- Use a controlled clock, explicit event history, and synchronization on commits or checkpoints.
  Give tests a deadline so a stalled dependency identifies the failing stage. Add expensive cases
  for distinct provider or deployment behavior.
- Set a wall-clock budget for each CI suite and record the baseline on the runner that will enforce
  it. For integration tests, record wait time, service startup, schema setup, test execution, and
  cleanup separately. Measure completed cases per second at several concurrency levels and choose
  the lowest concurrency that meets the budget. For example, 1,600 provider cases in ten minutes
  require at least 2.7 completed cases per second across the lane, including setup and teardown.
- Add coverage at the boundary where a deliberate change to the rule would make the test fail.
  Move repeated business assertions into the unit suite once it can prove them. Keep integration
  and functional assertions about the dependency or entry point the test exercises.

## Prompt for a coding agent

Copy this prompt into your coding agent and fill in the feature brief. Use the
[agent recipes](agent-recipes.md) for implementation steps and the examples below for fixtures.

```text
Write tests for this Portia feature.

Feature and entry point
<Name the command, query, projector, reactor, or API route.>
Business promise and why it matters
<Describe the valid case, the refusal or failure, and what the caller should see.>
Decision owner and proof
<Name the aggregate or other authority. Say which state, event, or response proves the outcome.>
Access and recovery
<Name the allowed actor and tenant or resource boundaries. Describe retry, replay, or recovery if relevant.>

1. Read the repo's instructions and the feature's normal registration and entry points. Find the
   closest existing test and use the Portia version already selected by the application. Identify
   the specific behavior the test should catch and choose the smallest environment that can prove it.
   The package names and fixture methods below describe Portia 0.20 and later. Check the installed
   version's APIs before changing package references in an older application.

2. Use xUnit v3 and mirror the production feature layout under the test projects. Use
   {App}.Core.Tests for service-free unit and component cases, {App}.Integration.Tests for
   real dependency behavior, and {App}.Functional.Tests for the actual hosted entry points.
   Keep container and host dependencies in the tests that need them.

3. Select packages for the boundary under test.
   - For unit and component tests use Cntryl.Portia.Testing. Exercise local invariants with
     AggregateScenario<T>, commands and queries with ApplicationFixture and an explicit actor,
     read-model updates with ProjectorScenario, and outgoing effects with ReactorScenario.
     Use ReactorScenario.RespondTo and SentRequests for outgoing decisions and SentDispatches for
     the actor, correlation, causation, or logical request identity.
     Use InMemoryProjectionStore for a test repository that needs the projection batch contract.
   - For real persistence use Cntryl.Portia.Testing.Fitz or Cntryl.Portia.Testing.Cassie. Reuse
     feature registration and schema initialization. Use FitzTestFixture.CreateApplicationAsync
     or CassieTestFixture.CreateDatabaseAsync to exercise a repository without starting a host.
     Use CassieTestDatabase.WriteProjectionAsync to seed read-model rows in a repository test.
     Give each test an isolated database or broker. For a provider without a Portia fixture,
     provision it with the application's existing Testcontainers setup or equivalent fixture.
     Keep the configured write policy unless that policy is the behavior under test. Exercise
     the provider for query semantics, constraints, rollback, checkpoints, and restart behavior.
   - For API or worker journeys use Cntryl.Portia.Testing.Xunit. Use
     Cntryl.Portia.Testing.Xunit.AspNetCore for TestServer and Cntryl.Portia.Testing.Mcp
     for MCP protocol tests. Start the real entry points with StartWebHostAsync or StartHostAsync.
     Give cooperating hosts one test-owned environment. Add Fitz with AddBrokerAsync and Cassie
     with AddDatabaseAsync in the CreateTestAsync resource callback.
     Use the application's real credential path when testing authentication. Supply a test
     principal when the case starts after authentication and exercises application authorization.

4. Add NSubstitute to the test project when a case needs a substitute. Use it at an
   application-owned interface when the test needs one controlled answer,
   such as a missing row or gateway refusal, or when sending an effect is the required outcome.
   Set up the arguments that carry business meaning, such as tenant, resource, and operation ID.
   Use a fresh substitute per test. Assert interactions with Received or DidNotReceive only
   when the interaction is the contract. A small stateful fake can serve repeated reads and
   writes. Keep Portia dispatch, checkpointing, and the decision owner real. Use the actual provider
   when SQL, delivery, transaction, or durability semantics determine the answer.

5. Use // Arrange, // Act, and // Assert in that order. Give each case one behavior it can fail
   for and name that behavior and its condition, such as ShouldRejectDepositGivenZeroAmount.
   Arrange explicit history and test identities.
   In Act, invoke the normal entry point. Capture an expected exception with Record.Exception
   or Record.ExceptionAsync in Act and verify its type and relevant details in Assert. Assert
   what the caller sees and what committed, stayed unchanged, or must still be resolved. For a
   regression, write the test first and confirm the failure matches the missing behavior before
   changing production code. Use a theory for variations of the same rule.

6. For work across decision owners, arrange a race where an advisory check succeeds and the
   owning participant later refuses. Assert a durable pending state, the recorded participant
   outcome, and the resulting rejection, compensation, or intervention. Verify that completion
   requires the authoritative outcome. When replay matters, reuse the same business ID and assert
   one committed decision or effect. Reconcile an unknown outcome before asserting completion.
   A recorded business refusal can be processed successfully. A failed processing result keeps
   progress at the last committed checkpoint.

7. Use a controlled clock, explicit ordering, and the test cancellation token. Drain in-memory
   participants with ApplicationFixture.RunUntilIdleAsync. For hosted tests, WaitForProcessorAsync<T>
   observes progress through the source tail it captured. Wait for later business outcomes with
   PortiaTest.WaitForOutcomeAsync and assert the outcome itself. Give waits a deadline and let
   unexpected errors surface. Use independent test resources so cases can run in parallel.

8. Run the focused regression, then run the affected test project. Run real-provider or hosted
   cases when the change crosses those boundaries. Report the decision owner, what the caller
   sees, the committed proof, and the exact verification performed. Identify any boundary that
   still lacks a test or could not run.
```

## Scenario recipes

`Cntryl.Portia.Testing` runs your aggregates, requests, projectors, and reactors through Portia's real
lifecycle and leaves most assertions to the test framework you already use. `DomainEvent` equality compares
type and business data and ignores the metadata Portia attaches. Records with collection members still use
the collection's own equality, which is often reference equality. Use `EventAssert.Equal(expected, actual)`
to compare event payloads structurally, including nested records and ordered collections:

```csharp
EventAssert.Equal([new CriteriaRevised(["a", "b"])], scenario.PendingEvents);
```

### Assert a committed history

After sending commands and replaying any retries, use `EventAssert.StreamAsync` once per owning
stream to check the event types, their order, and the exact record count. Each expectation can
also check the payload or metadata. Pass an empty list for a stream that should have no records.

```csharp
await EventAssert.StreamAsync(events, postingStream,
    [EventAssert.Expect<TransactionPosted>(posting => posting.AmountCents == 125)], ct);
await EventAssert.StreamAsync(events, refusedPostingStream, [], ct);
```

The assertion checks physical offsets from zero and includes audit records. Keep exact-offset
reads when the position itself is evidence the test needs, such as a projection checkpoint's
source record. [Accounts history test](../example/test/Acme.Accounts.Core.Tests/AccountFeatureTests.cs)

### Waiting for processors

With in-memory events, drain the registered processors for the tenants in the test. The fixture also
runs global processors. Each pass uses the processor's real checkpoint and a failed pass surfaces
its error.

```csharp
await app.RunUntilIdleAsync([tenant], ct);
```

Use an empty tenant list for global-only applications. A drain requires a registered processor and
an explicit tenant selection whenever there are tenant-scoped processors.

With hosted workers, use `WaitForProcessorAsync<T>(tenant, ct: ct)` to synchronize through the
events already committed. To observe a business outcome, poll the application read that returns it.

```csharp
var balance = await PortiaTest.WaitForOutcomeAsync(
    "the account balance to reach 625 cents",
    token => ReadBalanceAsync(client, accountId, token),
    observed => observed?.BalanceCents == 625,
    ct: ct);
```

Each observation completes before the next starts. Map an expected pending response, such as HTTP
404 while the account is being projected, to a value the completion predicate can recognize.
Unexpected read errors surface immediately. The default timeout is 30 seconds and reports the
last observation.

## Aggregates

Give history as plain events and run an operation the way a handler would. Portia attaches metadata to bare
events and numbers them from the aggregate's current version; an event you seeded yourself with
`DomainEventSeed.Attach` replays unchanged.

```csharp
var scenario = new AggregateScenario<Account>(new Account(id))
    .Given(new Opened(), new Deposited(10));

var result = scenario.WhenCommitOnSuccess(account => account.Withdraw(15));

Assert.Equal(RequestErrorKind.Conflict, result.Error!.Kind);
Assert.Empty(scenario.PendingEvents);
```

`When` applies the returned `AggregateOutcome` as `IAggregateExecutor` does: after `Commit`, what the
operation raised or audited stays in `PendingEvents` and `PendingAudits`, which is exactly what a save would
write, until the next `Given` or `When` saves them as the executor would have; after `Discard`, or an
operation that throws, nothing does, and the instance refuses further operations exactly as in production. A value-returning operation returns its `Result<TOut>`. Operations that
return nothing can be called on `scenario.Aggregate` directly.

For operations that return `Result` or `Result<TOut>`, use `WhenCommitOnSuccess` to apply the common
commit-on-success rule without constructing an `AggregateOutcome` at each call site. Use `When` with an
explicit outcome when a failure must still commit an audit or another record.

## Requests

Compose one `ApplicationFixture` per test from the feature's shared registration. Send commands
and queries with an explicit actor. Use `StreamAsync` and ordinary `await foreach` for streaming
requests. Each call uses the registered request bus in a fresh scope, and a stream keeps that scope
until enumeration ends. Dispatch returns the application's results and propagates the bus's
exceptions, including an in-process `EventStreamConcurrencyException`.

For a query that needs a projected account, replace the read port in the composition callback.
The example uses NSubstitute and `Microsoft.Extensions.DependencyInjection.Extensions`.

```csharp
// Arrange
var expected = new AccountReadModel(accountId, 625);
var accounts = Substitute.For<IAccountReadRepository>();
accounts.GetAsync(tenant, accountId, Arg.Any<CancellationToken>())
    .Returns(ValueTask.FromResult<Result<AccountReadModel>>(expected));
await using var app = new ApplicationFixture(portia =>
{
    portia.AddAccountsFeature(tenant, configuration);
    portia.Services.Replace(ServiceDescriptor.Scoped(_ => accounts));
});

// Act
var result = await app.SendAsync(new GetAccount(tenant, accountId), member, ct);

// Assert
Assert.True(result.IsSuccess);
Assert.Equal(expected, result.Value);
```

Use `app.Services` to resolve an application repository when the test needs to check committed
state. See the [Accounts unit tests](../example/test/Acme.Accounts.Core.Tests/AccountFeatureTests.cs)
for an authorized query and a denied command.

To prepare committed history for a handler, append identified events at the exact address the
application reads. Use the application's stream address builder when it has one. Append at expected
version zero for a fresh stream, and attach each event's aggregate ID and committed version.

```csharp
var events = app.Services.GetRequiredService<IEventStore>();
await events.AppendAsync(Account.StreamFor(tenant, accountId), 0,
    [DomainEventSeed.Attach(new AccountOpened(owner), accountId, 1)], ct);
await events.AppendAsync(Transaction.StreamFor(tenant, transactionId), 0,
    [DomainEventSeed.Attach(new TransactionPosted(accountId, 125), transactionId, 1)], ct);
```

Use the real commands when authorization, the aggregate's decision, or which events get committed
is part of the behavior under test.

## Projectors

A projector writes through the application's repository. Derive a test repository from
`InMemoryProjectionStore` so its implementation can focus on the data it reads and writes. Use the
application's projector registration and assert the resulting read model.

```csharp
// Arrange
var accounts = new InMemoryAccountRepository(tenant, null);
var scenario = new ProjectorScenario(tenant)
    .Given(accountId, new AccountOpened(owner))
    .Given(Uuid.CreateVersion4(), new TransactionPosted(accountId, 125));
var identity = new CheckpointIdentity(AccountsPortiaExtensions.ProjectorName,
    EventStreamPattern.ForPattern(tenant.Value, AccountsPortiaExtensions.StreamArea));

// Act
await scenario.RunAsync<AccountProjector>(portia =>
{
    portia.Services.AddScoped<IAccountProjectionRepository>(_ => accounts);
    portia.AddAccountProjection(AccountsPortiaExtensions.BalanceProjection());
}, ct);

// Assert
Assert.Equal(new AccountReadModel(accountId, 125), (await accounts.GetAsync(tenant, accountId, ct)).Value);
Assert.NotEqual(ProjectionCheckpoint.Start, await accounts.LoadCheckpointAsync(identity, ct));
```

The runner and any injected event reader share the scenario's synthetic history. Each scenario
runs once. Events given for the same aggregate ID receive successive versions,
including across interleaved `Given` calls. Use a fresh test repository for synthetic history.
To exercise two committed updates, dispatch real commands with a processor drain between them.

Use `GivenRecords` in projector or reactor scenarios when you have committed
`DomainEventRecord` values. The scenario preserves their stream addresses, event metadata,
and supplied order. A record outside the bound pattern fails before processing. The scenario
store assigns new offsets and cursors. Plain events supplied through `Given` form synthetic
history for the processor's pattern.

When a test sends several commands through the fixture and needs to advance one registered
processor between them, call `fixture.RunProcessorUntilIdleAsync<TProcessor>(tenant, ct)`. It reads
from the configured event source, resumes at the saved checkpoint, and returns committed
progress. Supply the tenant for a tenant-scoped processor and omit it for a global one. For
hosted workers, use the processor waits to observe progress from the worker's own passes.

For a rebuild check, seed one committed history and run it into two independent, empty repositories.
Read both results and compare them to the expected business state. A deposit is supposed to add to
an existing balance. Replaying the deposit into a fresh generation demonstrates the rebuild
contract. Use a provider integration test when the claim includes checkpoint recovery, native SQL
semantics, or switching readers between generations. See the
[Cassie recovery example](../test/Portia.Cassie.Tests/Cassie/CassieProjectionPolicyTests.cs).

### Test a versioned Cassie repository

A scenario using an automatic generation needs a store that supports activation. Use a live or
manual identity for in-memory tests. For automatic activation, use `CassieTestFixture` and a real
Cassie repository so the test exercises schema preparation, replay, and activation.

For a Cassie repository test, use an isolated Cassie database and the same
`ProjectorScenario.RunAsync<T>` route with the actual store registration. See the
[broker-free Cassie repository test](../test/Portia.Cassie.Tests/Cassie/CassieProjectionReplayTests.cs).

## Reactors

Run the registered reactor for the triggering fact. The scenario supplies a request bus that records
the outgoing requests in `SentRequests`. Commands without a result succeed by default. Use
`RespondTo<TRequest>` when the downstream decision changes the reactor's behavior.

```csharp
var scenario = new ReactorScenario()
    .Given(new UserCreated(userId));

await scenario.RunAsync<WelcomeHandler>(portia => portia.AddWelcomeFeature(), ct);

Assert.Equal<IRequestBase>([new SendWelcomeEmail(userId)], scenario.SentRequests);
```

Script the response to a result-bearing request with `RespondTo<TRequest, TOut>`. The bus records the
request and returns the supplied `Result<TOut>` each time the reactor sends that concrete request type.

```csharp
var scenario = new ReactorScenario()
    .RespondTo<GetAccountStatus, AccountStatus>(Result<AccountStatus>.Success(AccountStatus.Active));
```

Use `RespondToStream<TRequest, TOut>` to supply the items for a stream request. The bus records the
request and yields the items in order.

```csharp
var scenario = new ReactorScenario()
    .RespondToStream<ListRecipients, string>("ops@example.com", "support@example.com");
```

For a result-bearing request, `RespondByDefault<TOut>` supplies a fallback when there is no exact
script. A result or stream request without an applicable script fails with an error naming the
missing script.

For replay, attach metadata to the triggering event once and give that identified event to two
fresh scenarios using the same reactor registration. Compare the outgoing operation ID and
logical metadata in `Assert.Single(scenario.SentDispatches).Context`. Also assert the expected
actor and causal event ID. Execution IDs identify individual attempts. Portia's
[reactor scenario tests](../test/Portia.Testing.Tests/Testing/ReactorScenarioTests.cs) demonstrate this
using `context.CreateEffectId` and `SendAsync`. To prove the business outcome when a receiving
owner sees the same operation twice, dispatch both attempts through `ApplicationFixture` with the
actual receiving handler and assert one committed decision.

`Given` attaches metadata to bare events. Create separate events for unrelated scenarios and reuse
an already identified event when modeling replay of the same committed fact.

Pass the tenant to the scenario constructor for tenant-scoped processors. Each such scenario
places the events on that tenant's streams. The parameterless constructor serves global processors.

Given events are delivered from streams in the component's own realm and area, one stream per aggregate ID.
When a component reads the resource of the stream an event came from, such as a composite
`{ownerId}.{recordId}`, name the resource and the events arrive from that stream:

```csharp
var scenario = new ReactorScenario()
    .Given($"{ownerId}.{recordId}", new RecordFiled(recordId))
    .RespondTo<NotifyOwner>(Result.Success);
```

The call is the same for a single-realm component and a tenant-scoped one, because the realm still comes
from the component's pattern. Bare events on a named resource form that stream's own aggregate. A resource
the component's pattern excludes fails the run rather than silently delivering nothing.


Event payload assertions compare public instance fields and publicly readable, non-indexed
properties recursively. They exclude Portia metadata, static members, and private getters; ordered
collections and cycles retain their existing comparison behavior. Use an application assertion or
comparer for payload state outside those supported members. Mismatches identify event/member/index paths.

Portia tests the [checkpoint failure and recovery contract](../test/Portia.Testing.Tests/Testing/ReactorScenarioTests.cs)
through its real runner. Application tests use scenarios to exercise the behavior that runs when
the processor receives a fact.

### Cancellation and finite request streams

Pass the test token to `SendAsync` or `StreamAsync` so cancellation reaches dispatch. Break out
of `await foreach` when you have seen enough items. Ending enumeration releases the request
scope, including when dispatch or enumeration fails.

```csharp
await foreach (var item in app.StreamAsync(listAccounts, member, ct))
{
    Assert.Equal(accountId, item.AccountId);
    break;
}
```
