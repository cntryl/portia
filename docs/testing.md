# Testing applications

Start each test with the business promise, the owner of the decision, and the evidence a caller or
operator can observe. Choose the cheapest environment that can produce that evidence. Put the
business rule in one focused test and cover the same path at a higher level when a new boundary,
such as SQL or HTTP authentication, introduces a different failure mode. Portia's own suite proves
pipeline ordering, transaction and checkpoint mechanics, and redelivery. Application tests prove
what a caller can do, what commits, and how the business resolves failure.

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

## Scenario recipes

`Cntryl.Portia.Testing` runs your aggregates, requests, projectors, and reactors through Portia's real
lifecycle and leaves most assertions to the test framework you already use. `DomainEvent` equality compares
type and business data and ignores the metadata Portia attaches. Records with collection members still use
the collection's own equality, which is often reference equality. Use `EventAssert.Equal(expected, actual)`
to compare event payloads structurally, including nested records and ordered collections:

```csharp
EventAssert.Equal([new CriteriaRevised(["a", "b"])], scenario.PendingEvents);
```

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
state. See the [Accounts unit tests](../example/test/Portia.Accounts.Core.Tests/AccountFeatureTests.cs)
for an authorized query and a denied command.

## Projectors

A projector writes through the application's repository. Derive a test repository from
`InMemoryProjectionStore` so its implementation can focus on the data it reads and writes. Use the
application's projector registration and assert the resulting read model.

```csharp
// Arrange
var accounts = new InMemoryAccountRepository();
var scenario = new ProjectorScenario(tenant)
    .Given(accountId, new AccountOpened(500), new FundsDeposited(125));
var identity = new CheckpointIdentity(AccountFeature.ProjectorName,
    EventStreamPattern.ForPattern(tenant.Value, AccountFeature.StreamArea));

// Act
await scenario.RunAsync<AccountProjector>(portia =>
{
    portia.Services.AddSingleton(accounts);
    portia.AddAccountProjection<InMemoryAccountRepository>();
}, ct);

// Assert
Assert.Equal(new AccountReadModel(accountId, 625), (await accounts.GetAsync(tenant, accountId, ct)).Value);
Assert.NotEqual(ProjectionCheckpoint.Start, await accounts.LoadCheckpointAsync(identity, ct));
```

The runner and any injected event reader share the scenario's synthetic history. Each scenario
runs once. Events given for the same aggregate ID receive successive versions,
including across interleaved `Given` calls. Use a fresh test repository for synthetic history.
To exercise two committed updates, dispatch real commands with a processor drain between them.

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

Use `ReactorScenario` to check the outgoing request selected for a fact. To test the business
outcome when a receiving owner sees the same request twice, dispatch through an `ApplicationFixture` with the actual
receiving handler and assert its committed application state.

`Given` attaches metadata to the event instances you pass, as raising them would. Construct events per test
rather than sharing one instance across scenarios.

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

Portia tests the [checkpoint failure and recovery contract](../test/Portia.Tests/Testing/ReactorScenarioTests.cs)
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
