# Testing applications

`Cntryl.Portia.Testing` runs your aggregates, requests, projectors, and reactors through Portia's real
lifecycle and leaves most assertions to the test framework you already use. `DomainEvent` equality compares
type and business data and ignores the metadata Portia attaches. Records with collection members still use
the collection's own equality, which is often reference equality. Use `EventAssert.Equal(expected, actual)`
to compare event payloads structurally, including nested records and ordered collections:

```csharp
EventAssert.Equal([new CriteriaRevised(["a", "b"])], scenario.PendingEvents);
```

| Testing | Use | Runs |
|---|---|---|
| An aggregate's decisions | `AggregateScenario<TAggregate>` | The aggregate in memory, with the executor's commit/discard rules |
| A request's lifecycle | `RequestScenario` | Authorization, pipeline behaviors, guards, and the handler |
| A projector | `ProjectorScenario` | `ProjectorRunner` over the given events, committing checkpoints in memory |
| A reactor | `ReactorScenario` | `ReactorRunner` over the given events, recording the requests it sends |
| A store adapter | The conformance suites | See [Projectors and reactors](projectors-and-reactors.md#storage-implementations) |

For real Cassie and Fitz services, see [parallel integration testing with xUnit v3](parallel-integration-testing.md)
for shared fixtures, bounded leases, isolation, and cleanup.

For a composition using `InMemoryEventStore`, `RunUntilIdleAsync` runs registered global workloads
and the selected tenant workloads through their actual checkpoints until a full round processes no
events. Stop hosted workers before using it:

```csharp
var result = await services.RunUntilIdleAsync(
    [new TenantId("acme")],
    new TestProcessorRunOptions { MaxPasses = 100, MaxEvents = 10_000 },
    cancellationToken);
```

The event limit counts source events processed by each workload. A processor failure is surfaced
instead of advancing progress on its behalf. The timeout depends on processors honoring cancellation;
this helper does not manufacture a business outcome for an unresolved operation.

For running hosted workers, capture a fence after the events to be observed have been committed,
then wait for their registered checkpoints:

```csharp
var fence = await services.CaptureFenceAsync([new TenantId("acme")], cancellationToken);
await fence.WaitForAsync(TimeSpan.FromSeconds(30), TimeSpan.FromMilliseconds(100), cancellationToken);
```

The event reader must implement `IDomainEventCursorComparer`; Fitz and the in-memory reader do.
The wait validates the captured target and checkpoint against the current source tail and uses the
provider's cursor ordering. Its timeout relies on cooperative cancellation by the source and checkpoint
providers. A fence covers events present at capture, not later events or the business outcomes of
cross-aggregate choreography. Assert the authoritative outcome separately. Capture fails when it
selects no processor identity, such as tenant workloads with no tenant passed, because an empty
fence would complete without waiting.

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

Build the service provider the way your application composes Portia, then describe one dispatch and what
should have happened. Awaiting runs the request once in a fresh scope and reports every unmet expectation
with the lifecycle it observed.

```csharp
await RequestScenario.For(services)
    .GivenActor(member)
    .When(new RenameAccount(id, "savings"))
    .ExpectAuthorized()
    .ExpectGuardFailed<MaintenanceWindowGuard>(RequestErrorKind.Conflict)
    .ExpectNotHandled();
```

The actor defaults to anonymous. `TestPermissionEvaluator.AllowAll()` and `DenyAll()` stand in for the
application's permission policy. A concurrency conflict is reported as the `Conflict` failure transports return; the bus itself rethrows `EventStreamConcurrencyException` to in-process callers.

Scenarios run when awaited or explicitly converted with `AsTask()`. Every `Expect…` returns a new,
immutable expectation value. Await or retain that returned value: awaiting an earlier value does not
observe assertions added to a discarded later value. `PORTIA107` warns about discarded statements,
discard assignments and expression-bodied void callbacks, including discarded assertion augmentation.
Use `kept = kept.ExpectHandled()` before `await kept`, or await the complete assertion chain.

A scenario always dispatches through Portia's own bus, since that is what it observes. An application that
decorates or replaces `IRequestBus` tests that wrapper by resolving its `IRequestBus` and dispatching through it
directly.

## Projectors

A projector writes through your own repository and commits progress through its `IProjectionStore`. Construct
a fake repository backed by `scenario.Store` for progress, inject it into the projector, and assert on its data.

```csharp
var scenario = new ProjectorScenario().Given(
    DomainEventSeed.Attach(new MoneyDeposited(10), accountId, 1),
    DomainEventSeed.Attach(new MoneyDeposited(5), accountId, 2));

var accounts = new InMemoryAccountRepository(scenario.Store);
await scenario.RunAsync(new AccountProjector(accounts), "AccountProjector", EventStreamPattern.ForTenant("balances"));

Assert.Equal(15, accounts.Balances[accountId]);
```

Bare events belong to one scenario aggregate; seed events with `DomainEventSeed.Attach` when the projector
depends on specific aggregate IDs. `RunAsync` resumes from the committed checkpoint, as a hosted projector
does, so calling `Given` and `RunAsync` again projects only the new events. The scenario's store cannot roll
back your repository, so a projector that fails mid-batch leaves its partial writes in a fake; test rollback
against the real repository with the projection-store conformance suite.

## Reactors

Construct the reactor with `scenario.Requests` as its `IRequestBus`. The bus records requests in
`SentRequests`. Commands without a result succeed by default. Use `RespondTo<TRequest>` to script a
different outcome.

```csharp
var scenario = new ReactorScenario()
    .Given(new UserCreated(userId))
    .RespondTo<SendWelcomeEmail>(RequestError.Conflict("bounced"));

await Assert.ThrowsAsync<ProcessorFailureException>(() =>
    scenario.RunAsync(new WelcomeReactor(scenario.Requests)));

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

Use `RunAsync` twice to exercise event redelivery. Each run reads from the start of the streams.
The recorded bus returns scripted responses. To exercise the real request handler, authorizers,
guards, and pipeline behaviors, use `RequestScenario` with the application's configured service provider.

`Given` attaches metadata to the event instances you pass, as raising them would. Construct events per test
rather than sharing one instance across scenarios.

Both component scenarios run a tenant-scoped component (`EventStreamPattern.ForTenant`) bound to the
`"scenario"` test tenant by default. Pass a `TenantId` to either scenario constructor to bind it to a
specific tenant, as hosting would bind it per tenant. For a tenant-scoped component, given events are
placed on that tenant's streams.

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

Projector and reactor scenarios drain finite histories through bounded production passes, including
histories larger than 4,096 events. A projector resumes its committed checkpoint across calls. A
reactor using `RunAsync` starts at the beginning on each separate run.

To test reactor recovery, inject a store implementing both `IProjectionCheckpointStore` and
`IConditionalProjectionCheckpointStore` into the reactor and call `RunFromCheckpointAsync`. The runner
uses conditional saves from that store. If a save throws, the error reaches the test. On the next
call on the same scenario with the same reactor identity and store, a failure before the write
causes redelivery, while a write that committed before its acknowledgement was lost resumes after
the committed event. The scenario's event cursors belong to that scenario's in-memory streams.
Cancellation and processing failures propagate. A fake application repository does not gain rollback
semantics from the scenario helper.

Event-store conformance compares the original appended concrete payload and complete metadata
against stream reads, stream-offset resumes, pattern reads, and every issued cursor resume. It also
requires `InvalidEventCursorException`, and no other failure, for a malformed cursor, an unbound
offset, a cursor issued for another area or scope, and a cursor issued by another store. When the
probe's reset discards history, it requires the same failure for a cursor issued before the reset. Seeds
include UTC timestamps, identities, correlation/causation, execution/actor attribution, and an audit
record. These exercised round-trip, ordering, isolation, and append-conflict checks do not establish
crash durability or atomicity under untested failure injection.

### Cancellation and finite request streams

Pass a caller token to `When(request, cancellationToken)` for commands, queries, or streams.
Cancellation propagates through the real request lifecycle and asynchronous enumeration; it is
reported as cancellation rather than a successful scenario result. The scenario disposes its
asynchronous service scope even when dispatch or enumeration throws.

For a long-running stream, use `When(streamRequest, maxItems: 10, cancellationToken)`.
The positive limit is validated before dispatch. The scenario collects at most ten items,
accepts earlier completion, and disposes the enumerator upon reaching the limit. `ExpectItems`
asserts exactly the sequence collected. Repeated awaits of the same expectations reuse its result.

### Running bounded processors manually

`ProjectorRunner.RunAsync` and `ReactorRunner.RunAsync` execute one bounded pass, not complete
catch-up. The default source budget is 4,096 records. `MaxBatchSize` bounds each transactional
commit separately (and is ignored by single-event processors). Keep the returned checkpoint and
run again until it does not advance. An empty pass means this reader observed no further progress;
it does not promise that another producer cannot append later. Cancellation interrupts the pass,
so restart from the authoritative committed checkpoint after a failure.

The compiled [manual example](../smoke/Portia.ProjectionStore.PackageConsumer/ManualBoundedPassExample.cs)
seeds 4,097 events, resumes both processors after the first 4,096, checks the final event, verifies
an empty pass, and exercises cancellation. Run it with
`dotnet run -c Release --project smoke/Portia.ProjectionStore.PackageConsumer`.
CI also runs this example against freshly packed packages. Returned checkpoints are sufficient
for this catch-up loop; no public pass-result API is needed.

## Fitz Portia and Cassie integration

Run the `CassieIntegration` category with both Compose services available, following
[the integration setup](../CONTRIBUTING.md). The tests use the published `Cntryl.Cassie` 0.2.1 client
against the `cassie:latest` image from `compose.yaml`. An application-owned `AccountRepository` derives from the library's
`CassieProjectionRepository`, implements the public `IProjectionStore` contract, and returns simple
`AccountReadModel` data. Hosted cases use `AddCassie` and `AddCassieProjection`.

The shared `ProjectionStoreConformance` suite checks disposal rollback, atomic model/checkpoint
commit, failed-commit rollback, stale writers, and generation/pattern isolation. The complete path
appends real events to Fitz, projects them into Cassie, and queries through a new repository scope.
It proves failed-handler rollback, resume without double increments, tenant and rebuild isolation,
automatic hosted retry of transient results, and immediate terminal failure for permanent results.
These are single-server SQL integration checks; crash durability, generation promotion, and graph,
time-series, or vector index visibility require their own qualification.
