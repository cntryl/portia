# Build a Portia feature with a coding agent

Give the agent a business promise and a case that could break it. For example, ask it to reject a
zero deposit while preserving the existing balance and recording no posting. Ask it
to show where the rule is enforced and which test proves it. Run the single-provider
[Accounts quickstart](../example/quickstart/README.md) and follow the
[developer journey](getting-started.md) through the command, ledger, projector, and reactor.

## Install Portia skills

| Skill | When to use it |
| --- | --- |
| [Application design](../skills/portia-application-design/SKILL.md) | Route a Portia feature, repair, review, or test to the smallest necessary set of component skills. |
| [Aggregate design](../skills/portia-aggregate-design/SKILL.md) | Choose an invariant owner and stream identity, define a lifecycle, or bound a growing history. |
| [Project structure](../skills/portia-project-structure/SKILL.md) | Place types and projects by ownership across Common, Core, adapters, hosts, features, roles, and tests. |
| [Command design](../skills/portia-command-design/SKILL.md) | Define a caller's action, inputs, authorization, retry result, or scheduled fan-out. |
| [Event design](../skills/portia-event-design/SKILL.md) | Define a committed business fact, its stable payload and discriminator, metadata, replay use, or schema evolution. |
| [Request authorization](../skills/portia-request-authorization/SKILL.md) | Classify actors and authorize commands, queries, retries, and entry points by tenant and resource. |
| [Validation authority](../skills/portia-validation-authority/SKILL.md) | Distinguish advisory checks from authoritative participant outcomes and explicit resolution. |
| [Query design](../skills/portia-query-design/SKILL.md) | Choose a read model, interpret its freshness, or define query authorization, absence, and pagination. |
| [Reactor design](../skills/portia-reactor-design/SKILL.md) | React to a committed event, obtain another owner's decision, or deliver an external effect. |
| [Projector design](../skills/portia-projector-design/SKILL.md) | Choose a repository, build or rebuild a read model, or prove model and checkpoint consistency. |
| [Test design](../skills/portia-test-design/SKILL.md) | Choose the unit, component, provider, or functional test boundary and organize test projects by feature or dependency. |
| [Test authoring](../skills/portia-test-authoring/SKILL.md) | Structure tests, use substitutes and scenario fixtures, assert replay and failure outcomes, and run the appropriate suite. |
| [Code review](../skills/portia-code-review/SKILL.md) | Trace a change through its entry point, commit boundaries, and failure paths. |

From the consuming repository, set `PORTIA_REF` to a Portia release tag that contains the skills
and matches the app's packages. For an unreleased package build, pin its source commit. The
GitHub CLI installs the skill files into the selected agent's project directory.
[GitHub CLI skill installation](https://cli.github.com/manual/gh_skill_install)

```sh
gh skill install cntryl/portia --all --agent codex --scope project --pin "$PORTIA_REF"
```

Commit the installed skills so agents use the same guidance across checkouts. When upgrading
Portia, install from the new ref and review the skill changes with the package changes. For manual
installation, copy the skill directories into your agent's project skills directory,
such as `.agents/skills/` for Codex.

Start broad work with the application router, then load only the component skills it selects.
The repository's `SkillContractTests` validate installation metadata, local skill links, moving
branch references, router coverage, and representative routes. When replacing an earlier install
that contains `portia-testing`, remove that obsolete directory so only the split design and
authoring skills remain.

Add a short rule in the application's agent instructions to load the matching skill before
designing or reviewing a Portia component. If a command needs a new owner or changes the owner's
invariant or replay bound, use both the aggregate and command skills. Use the application's analyzer
and test settings to enforce the behavior the skills call for.

## Give the agent a feature brief

Use the [test-design skill](../skills/portia-test-design/SKILL.md) to choose the test boundary and
the [test-authoring skill](../skills/portia-test-authoring/SKILL.md) to implement and run it. The
[copy-ready testing prompt](testing.md#prompt-for-a-coding-agent) includes package and fixture setup.

| Decision | What the human specifies |
| --- | --- |
| Business rule | What must always be true. Include a valid example and a refusal. |
| Decision owner | The stable identity under which the rule and the state it needs can commit together. |
| Lifecycle | The action, allowed starting states, resulting facts, and disposition for a duplicate or conflicting request. |
| Replay bound | What caps the facts and state under one identity, including repeated work and distinct refusals. |
| Access | Who may ask for the decision and which tenant and resource they may affect. |
| Evidence | What committed fact proves success, rejection, or completion. |
| Recovery | What the caller sees after a timeout, how a retry keeps its identity, and when an operator is needed. |
| Performance | Which operation needs a latency, throughput, or freshness target and under what load. |

Ask the agent to find the closest implementation and its public entry point before changing code.
It should return the affected rule, the owner, the test that will fail, and the highest-risk
assumption that still needs human confirmation. Let it use local naming and layout. Use the
[Accounts composition] and [Portia project structure](project-structure.md) when the project has
yet to establish its conventions.

When `PORTIA203` reports a feature's `Sources/` folder, ask the agent to list each type's caller,
the data it reads, and the decision that uses it. Have it propose a destination by responsibility
before moving files.
For example, a projected balance lookup belongs with the projection repository. An external
service belongs behind a feature port and a host adapter. A helper used for one rule belongs
with the handler or aggregate that owns the rule. Review each move against authorization and
freshness requirements. [Place dependencies by what they do](project-structure.md#place-dependencies-by-what-they-do)

## Model a new lifecycle

Use the [aggregate design skill](../skills/portia-aggregate-design/SKILL.md) or give the agent this
prompt when a feature adds or extends an aggregate.

> Name the rule that must commit atomically and the stable identity that owns it. List the facts
> one stream can record and the business lifecycle that bounds replay. Show what appends after
> two independent operations and after repeating the first. If the stream grows with unrelated
> activity, find the identity that owns that activity and show how the original invariant holds.

1. Ask for a transition table with the starting state, command, owning stream, fact to commit,
   and caller-visible result. Include refusal, exact replay, and a conflicting request using the
   same identity. Use the business's language for actions and facts. [Model the decision](aggregates.md#model-the-decision)
2. Write the smallest failing `AggregateScenario<T>` test. Seed the prior facts with `Given`,
   call the aggregate's decision, and assert the result and pending events. Use the same
   decision from the command handler through `IAggregateExecutor`. [Execute a decision](aggregates.md#execute-a-decision)
3. When completion needs another owner's decision, give the workflow an explicit waiting state
   and require a matching committed outcome. Exercise both branches through the reactor and
   request bus, including a lost reply and replay with the same identity. [Run the reservation workflow](validation-authority.md#run-the-order-and-inventory-workflow)
4. Prove bounded history through the public command path. Send independent operations and an exact
   retry. Use `EventAssert.StreamAsync` to check the facts and exact history length for each owner.
   If refusal is repeatable, include distinct refused requests in the test.
   [Accounts history test](../example/test/Acme.Accounts.Core.Tests/AccountFeatureTests.cs)

## Add or change an account rule

1. Find the authoritative command and its aggregate. Follow the [opening handler] to see how
   `IAggregateExecutor` hydrates [Account] and commits its ownership decision.
2. Add an `AggregateScenario<T>` case for the boundary and its adjacent valid value. Assert the
   decision and the resulting events. Make the invalid case prove that the balance and recorded
   facts are preserved. [Account feature tests]
3. Keep actor and resource access in the authorization pipeline. Give preflight guards read-only
   dependencies. Keep the consistency rule inside the authoritative command where concurrent
   changes are considered. [Request pipeline](request-pipeline.md)
4. Declare membership in the feature's selected request group, or register a component directly when
   the host selects it independently. Verify the rule through the
   public command entry point if dispatch, authorization, or HTTP mapping changed. Run the affected
   tests with the repository's warnings and analyzers enabled. [Accounts composition] ·
   [Testing](testing.md)

Run the existing rejection case before changing the rule.

```sh
dotnet test --project example/test/Acme.Accounts.Core.Tests/Acme.Accounts.Core.Tests.csproj -c Release \
  --filter-method '*ShouldRejectZeroPostingGivenNewTransaction'
```

A request result and a commit are separate decisions. Select the intended `AggregateOutcome` and
assert what the operation records. Use the existing idempotent open tests for a repeat that succeeds
without recording another opening. [Aggregate decisions](aggregates.md) · [Account feature tests]

## Add a query or a projection

Use [query design](../skills/portia-query-design/SKILL.md) for what the caller can read and how
the response represents lag or absence. Use [projector design](../skills/portia-projector-design/SKILL.md)
when the feature needs a read model derived from committed events.

1. Name the information the caller needs and how stale it may be. Shape a read model and place its
   query behind a read-only repository interface. [Account read model]
2. Apply committed facts in a deterministic projector. Store its changes and source checkpoint in
   the same backend transaction. Include the component, tenant and pattern, and rebuild generation
   when selecting the stored model and checkpoint. [Account projector] · [Projectors and reactors](projectors-and-reactors.md)
3. Declare the checkpoint identity in shared setup and pass it to the reader and to the Core
   feature's `AddProjector<TProjector, TWritePort>(identity)` registration. Register the concrete
   scoped repository in the Adapter's hosting extension. Choose the read and write port
   bindings independently in shared setup. Let query policy
   decide how to use `CaughtUp`, `Behind`, and `Unknown`. [Accounts storage]
4. Register the test write port with ordinary scoped DI and assert the projected value and
   committed checkpoint through `ProjectorScenario`. Use the request bus and processor waits
   to test a restart. Verify a manual candidate against live reads before cutover. Exercise
   `CheckpointIdentity.ForVersion` against real Cassie so the test observes activation after replay.
   [Account feature tests] · [Accounts host tests]
5. Give a quoted query latency or catch-up rate only after measuring a representative workload.
   Include the backend, event and tenant counts, batch settings, and projection freshness with
   the timing. [Performance and scaling](performance-and-scaling.md)

### Move a query off aggregate hydration

Start with what the caller needs to know. `GetAccount` reads a verified balance from its
repository after the account access check. The repository validates the opening and the
balance's source against committed facts. When the response needs a current fact or protected
content, authorize that read and fetch the required evidence or content through its owning port.
[GetAccount handler] · [Balance verification]

The Accounts host tests exercise all four outcomes through the existing routes.

| What the API knows | What the caller sees | Executable coverage |
| --- | --- | --- |
| A verified balance exists while a new deposit awaits projection. | `200` with the last verified balance. The worker restart makes the new balance visible. | [Deposit during worker restart] |
| The caught-up projection and source establish that the account is absent. | `404`. | [Confirmed missing account] |
| The account opened while the worker was stopped and the repository cannot verify its balance yet. | Retryable `503`. | [Account before the worker starts] |
| The caller lacks access to the account. | `403` without a call to the read repository or a load of protected data. | [Conditional query authorization] |

`WithdrawFunds` uses a caught-up balance to reject a likely shortfall early. It returns `503`
when freshness is unconfirmed. The transaction stream owns the posting decision. If the business
requires preventing overdrafts, the owner of the available funds must commit a reservation or
refusal and the calling workflow must consume that outcome before completion.
[Withdrawal handler] · [Withdrawal freshness test] · [Validation authority](validation-authority.md)

### Reuse a local read

Choose the repository and document how long its caller can tolerate stale data. Register a cache
in shared application composition and inject the named cache into that repository. This country
label lookup can serve the same label for up to 30 seconds.

```csharp
portia.AddLocalReadCache<CountryLabelKey, CountryLabel>("reference.country-labels",
    new LocalReadCacheOptions(sizeLimit: 256, pendingLimit: 32, maximumAge: TimeSpan.FromSeconds(30)),
    static (scope, key, ct) => scope.GetRequiredService<CountryLabelSource>().LoadAsync(key, ct));

readonly record struct CountryLabelKey(TenantId Tenant, string Country, string Language);

sealed class CountryLabelRepository(
    [FromKeyedServices("reference.country-labels")] LocalReadCache<CountryLabelKey, CountryLabel> labels)
{
    public ValueTask<CountryLabel?> GetAsync(CountryLabelKey key, CancellationToken ct) => labels.GetAsync(key, ct);
}
```

Include the tenant, every query input, and any applicable visibility and generation in the immutable
key. Run authorization before the repository. Load from the configured provider in the fresh scope
using only that key. Successful immutable values can be reused until their age from load start
reaches the configured limit. When retained capacity is full, the oldest retained value is evicted.
The pending limit caps each of three groups independently. Up to that many distinct keys can
have a shared load, the same number of extra callers can join those loads across all keys, and
that many additional distinct-key callers can bypass sharing. All loads compete for the same
bounded number of provider slots. Bypasses do not populate the retained cache.

A canceled caller releases its wait or cancels its own bypass. Other callers can still use a
shared load. Host shutdown cancels queued and active loads. Asynchronous cache disposal drains
their scopes. Nulls, faults, and canceled loads are eligible for a fresh read.

When a group fills, further requests for its capacity receive `LocalReadCacheCapacityException`.
Map this to a retryable service-busy response so callers can distinguish overload from a missing
record. [Executable reference-data fixture](../test/Portia.Tests/Hosting/ReferenceDataCacheTests.cs)

Accounts uses a maximum age of zero with `Accounts__ShareBalanceReads=true`. Overlapping balance
queries can share one projection snapshot. Each query verifies its opening and latest posting against
the live event store before serving that balance. Freshness observations and bootstrap readiness
read directly. A capacity refusal produces HTTP 503 with the `Portia-Transient` header set to `true`.
Observe `portia.read_cache.operation` on the `Cntryl.Portia` meter with `portia.cache.name`
and `portia.operation` dimensions for hits, misses, shared loads, bypasses, evictions, and `capacity-rejected`.
[Accounts composition](../example/src/Acme.Accounts.Host/Persistence/AccountsStorage.cs) ·
[Account projection reader](../example/src/Acme.Accounts.Support.Host/Persistence/AccountProjectionReader.cs)

### Review a history fold

For each value a history loop carries across events, identify the decision it represents, who
already owns it, and which caller consumes it. If an aggregate already tracks the current
state, read it through that owner for command-side work or through an owner-derived projection
for queries. Keep the rule that changes the state in the owner. A read across aggregate
boundaries can inform preflight. A workflow still needs the owning participant's committed
decision before it completes. [Validation authority]

In Compliance, `FindingAggregate.Closed` tracks the current closure. `FindingReader.ComposeAsync`
also tracks the current closure while building a timeline from close and reopen facts. The
timeline needs those facts in order. The current-closure field can use the aggregate's current
closure fact, or a read model that carries that fact, and load its content once. A useful
regression checks close, reopen, and close again. The current view shows the second closure
and the timeline retains all three events.
[Finding aggregate](https://github.com/bdgrz/compliance-core/blob/552eea12012c1411687332b42fcbf8f0a0aa8116/src/Compliance.Core/Features/Remediation/Aggregates/FindingAggregate.cs#L188) ·
[Finding reader](https://github.com/bdgrz/compliance-core/blob/552eea12012c1411687332b42fcbf8f0a0aa8116/src/Compliance.Core/Features/Remediation/Readers/FindingReader.cs#L67)

The same switch builds the timeline and recovers current state. Review what each accumulator
represents before flagging the code. Aggregate rehydration, owned child entities, projector
reducers, generated reaction dispatch, ordered history views, and checks for one committed fact
all have legitimate reasons to inspect event types.

## Coordinate decisions across business records

1. Describe the local rules each participant can enforce and the committed outcomes the parent
   operation requires. Specify a visible pending state before issuing follow-up requests.
2. Treat a lookup outside the write boundary as preflight. Even after the lookup succeeds,
   dispatch an authoritative participant command with a stable business operation ID.
   Accounts withdrawals check freshness before asking the ledger owner for a decision. When two
   withdrawals pass preflight and together exceed the available balance, the ledger commits one
   acceptance and one refusal. [Projection preflight] · [Ledger race]
3. Apply the committed outcome through the parent aggregate's command. Record a rejection,
   compensation request, or intervention outcome when a participant refuses. A missing response
   keeps the operation pending until its outcome can be reconciled. Use typed
   `SendAsync(command, reactorContext, ct)` to obtain the participant's decision and carry the
   actor and causation. [Reactor command outcomes](reactor-command-outcomes-design.md)
4. On replay, reuse the same command and effect identity and reconcile the participant's stored
   decision. Return processing success once the required business decision is recorded. A failed
   processing result means work remains incomplete and the processor cannot advance.
5. Write the race first. Let the preflight pass with a caught-up observation, let another operation
   consume the resource, and replay the original trigger. Assert one durable refusal, one terminal parent decision,
   and no completion without the required positive outcome. Lose a participant reply and replay while
   the parent write is unavailable. Verify that the order stays pending and processor progress
   remains at its last committed checkpoint. [Validation authority] ·
   [Executable reservation race]

### Trace an Accounts posting

The [HTTP routes] use generated bindings to dispatch `DepositFunds` and `WithdrawFunds` through
Accounts authorization to their handlers. Both delegate settlement to `TransactionPosting`.
The withdrawal handler supplies a caught-up balance check for new debits. The posting service
validates the issued actor and the positive, bounded amount before applying the sign.
[Deposit handler] · [Withdrawal handler] · [Posting service]

The tenant and request ID identify the transaction. One intent fixes the account, signed amount,
actor, and starting period. One terminal fact records acceptance or refusal. The service confirms
the original terms before running new admission checks. An exact accepted retry returns success,
an exact refused retry returns its conflict, and an exact pending retry resumes settlement.
Changed terms under the same ID return a conflict. The aggregate executor hydrates the transaction
again at the write boundary, so an exact commit made during admission takes precedence.
[Exact deposit retry] · [Commit during denied admission]

The balance period for the tenant, account, and statement period serializes credits and debits.
It keeps one opening and at most 32 distinct decisions, including refusals. The closing balance
of a sealed period opens its successor. [Balance period] · [Bounded histories] · [Period rollover]

| Outcome | Durable facts and caller result |
| --- | --- |
| Fresh admission refusal | With the intent still absent, a paused operation returns a retryable conflict, a missing opening returns `NotFound`, and a projected shortfall returns a conflict. An unconfirmed projection returns retryable `Unavailable`. The transaction stream stays empty. |
| Authoritative decision | After the period commits `BalanceSettled`, the transaction commits `TransactionPosted` or `TransactionRefused` for the same terms. The caller sees success or the recorded conflict. A refusal can follow a successful advisory check. |
| Pending settlement | A committed intent stays pending while its ledger outcome cannot be confirmed. Retry with the same ID and terms after a lost response or an unknown commit. The reactor verifies the intent and resumes from the recorded period. Once acceptance or refusal is durable, the reactor can advance. |

Four append contention failures return retryable `Unavailable` with the same ID available for
another attempt. [Posting service] · [Empty stream after advisory shortfall] · [Unconfirmed balance] ·
[Authoritative ledger race] · [Lost response and reconciliation] · [Unknown HTTP commit]

Typed application-local forwarding methods could shorten the calls. In this sketch,
`CheckProjectedFundsAsync` is the withdrawal handler's existing balance check given a name.

```csharp
// Current calls in the deposit and withdrawal handlers
postings.PostAsync(context.Request, context, debit: false, ct);
postings.PostAsync(context.Request, context, debit: true, ct, CheckProjectedFundsAsync);

// Candidate calls with typed forwarding methods in TransactionPosting
postings.DepositAsync(context, ct);
postings.WithdrawAsync(context, CheckProjectedFundsAsync, ct);
```

Keep the current split. The two forwarding methods would shorten the call sites while retaining
the same admission check, atomic owners, and replay. The existing feature-local service already
shares that work across both commands and uses the Portia executor for each atomic write.

### Record a receipt from committed evidence

The [posting receipt tests] run a registered Accounts reactor through its saved checkpoint. The
reactor captures `DomainEventPosition.FromRecord(context.Source)` from a committed `TransactionPosted`,
then sends `RecordPostingReceipt` with the tenant, account, transaction, and source position. Use
`context.CreateEffectId("record-posting-receipt")` as the request ID and pass the reaction context
to `SendAsync` so the command inherits the system actor and causal event ID.

Authorize the system request and validate the tenant, expected transaction stream, and causation
before reading. Use `IDomainEventReader.ReadRecordAsync` at the physical offset. Verify the
returned stream, offset, event ID, event type, and account, then take the amount from that record.
The aggregate revision counts state changes. The physical offset addresses a stored record.

The receipt aggregate commits once per tenant and transaction and confirms exact replays. Missing
evidence returns retryable unavailable. A mismatch refuses the receipt and needs investigation.
The reactor propagates both failures, so its checkpoint stays before the unresolved posting.
When a receipt append commits but the acknowledgment is lost, replay finds the existing receipt
and advances the checkpoint without another append. [Posting receipt tests]

## Send a message once and recover

A send and its outcome record cannot commit together. Give each logical send its own aggregate
and follow the [tracking contract](communications.md#tracking-a-send). The
[send recovery tests] run a registered reactor with `FakeSmsSender` through these cases:

| Case | Durable facts and reactor progress |
| --- | --- |
| Worker stops after submission | Replay finds the open attempt and records unknown. One submission. |
| Sender returns unknown | Unknown is recorded. A worker replaying the intent does not send. |
| Delivery event, delivered twice | One confirmation settles the send. |
| Throttled | The attempt closes and the reactor returns `Unavailable`, so its checkpoint stays. The retry uses the same `SendId`. |
| Every attempt throttled | The third throttle abandons the send and the reactor advances. |

The [sample aggregate] claims the attempt in the command that answers whether to send, so a
replay cannot grant a second submission. A replay repeats the claim's request ID, and the aggregate
answers from its recorded state, never from that ID. The reactor's `Result` reports whether processing is complete; the
aggregate holds the send's business status. The sample limits a send to three attempts, which
bounds its stream at eight facts. Decide who resolves unknown and abandoned sends.

## Fan out scheduled commands

For independently due work, schedule a reconciliation command that reads one bounded page of
candidates and enqueues a typed command per owner through `IRequestQueuePublisher`. For example,
`ReconcileDueReservations` finds reservations due for expiry and enqueues `ExpireReservation`
with the reservation and expected expiry. Carry the sweep's causal context and use the application's
queue credential. The queue worker runs the usual authorization. The reservation owner checks
whether the expiry still applies before committing. Use the same operation ID for the same reservation
and expiry, and keep it discoverable until it reaches a terminal outcome. The next sweep also finds
work that became due during a missed firing.

For a child command with a fixed queue route, the sweep's publication loop can use the causal
enqueue overload directly. The page carries each child's stable operation ID.

```csharp
foreach (var reservation in page)
{
    await queue.EnqueueAsync(
        new ExpireReservation(reservation.Id, reservation.DueAt, reservation.OperationId),
        RequestRouteValues.None, workerCredential, context, ct);
}
```

Pass concrete route values for a child route with wildcard segments.

Use `EnqueueOnFiring` when the sweep itself should run as ordinary queue work. The sweep's schedule
handoff and the sweep's child publications are separate operations. Use a fresh request ID per recurring
firing by default. Keep each child's operation ID stable across sweeps and redeliveries.
[Schedule queue handoff](fitz.md#hand-off-single-schedule-firings-to-a-queue)

If the caller needs a batch outcome, give each run or bounded page its own identity and commit its
intent. A reactor sends the owner commands from that committed intent and records their outcomes
through the batch owner. Give each child a stable operation ID derived from the run and child
identity. Keep unknown outcomes pending, and record the business resolution for refusals. If child
outcomes arrive as later events, let the reactor finish each trigger's work and handle those outcomes
as separate triggers. Keep required work recoverable from durable state even if a queue handoff
was acknowledged. [Fitz delivery](fitz.md#queue-acceptance-and-crash-recovery) · [Validation authority]

Use a typed owner command for every child. Advisory discovery can be stale, so a child checks its
current state at its own commit boundary.
The [command boundary analyzers](project-structure.md#command-and-stream-boundaries) apply to scheduled
commands as well. They check direct commits and stream access. Test recovery by missing a firing,
interrupting between child commits, and losing an acknowledgment after a child commits. For a
tracked batch, assert that it stays pending until the required outcomes are recorded.

## Run startup business logic

Register an `IBootstrapHandler` with `AddBootstrap<THandler>(name)` alongside the worker's reactors.
Choose `WorkloadScope.PerTenant` for an invariant each tenant owns and read the tenant from
`WorkloadContext`. Dispatch commands through the normal request bus and reuse their business
identities across assignments. Test that only the assigned worker runs the handler and that a new
owner leaves an already-committed operation intact.

Use `PortiaRetry.RunAsync` when re-evaluating application work in a fresh scope is safe. Confirmed
write contention and explicitly transient processing failures can retry within the configured bound.
Business refusals and unknown commits return for application resolution.

[Developer journey](getting-started.md#6-bootstrap-on-startup) ·
[Accounts startup test](../example/test/Acme.Accounts.Functional.Tests/AccountBootstrapHostTests.cs)

## Diagnose a failed processor

Read its status and committed checkpoint before changing anything. A successful read from a
projection describes observed progress. For an unconfirmed commit, reload the authoritative
checkpoint before replaying. Keep the workload name, source pattern, and effect names unchanged, so
that replayed effects keep their identities. Fix the cause, restart the worker, then verify that the
checkpoint passes the event that failed and that the business outcome is recorded.
[Processor operations](operations.md) · [Workload execution design](workload-execution-design.md)

When handing back a change, state the business promise, its decision owner, the proof from tests,
and any unverified behavior. If performance was part of the brief, include the measured result
and the conditions that produced it.

[Account]: ../example/src/Acme.Accounts.Core/Features/Accounts/Aggregates/Account.cs
[opening handler]: ../example/src/Acme.Accounts.Core/Features/Accounts/Handlers/OpenAccountHandler.cs
[Accounts composition]: ../example/src/Acme.Accounts.Core/Features/Accounts/AccountsPortiaExtensions.cs
[Account read model]: ../example/src/Acme.Accounts.Common/Features/Accounts/Models/AccountReadModel.cs
[Account projector]: ../example/src/Acme.Accounts.Core/Features/Accounts/Projectors/AccountProjector.cs
[GetAccount handler]: ../example/src/Acme.Accounts.Core/Features/Accounts/Handlers/GetAccountHandler.cs
[Balance verification]: ../example/src/Acme.Accounts.Support.Host/Persistence/AccountProjectionReader.cs
[Deposit during worker restart]: ../example/test/Acme.Accounts.Functional.Tests/AccountWorkerRestartTests.cs#L61
[Confirmed missing account]: ../example/test/Acme.Accounts.Functional.Tests/AccountBalanceTests.cs#L230
[Account before the worker starts]: ../example/test/Acme.Accounts.Functional.Tests/AccountHostTests.cs#L96
[Conditional query authorization]: ../example/test/Acme.Accounts.Functional.Tests/AccountBalanceTests.cs#L22
[Withdrawal handler]: ../example/src/Acme.Accounts.Core/Features/Transactions/Handlers/WithdrawFundsHandler.cs
[Withdrawal freshness test]: ../example/test/Acme.Accounts.Functional.Tests/AccountWorkerRestartTests.cs#L17
[Posting receipt tests]: ../example/test/Acme.Accounts.Core.Tests/PostingReceiptTests.cs
[send recovery tests]: ../test/Portia.Communications.Tests/Recovery/ShopReceiptRecoveryTests.cs
[sample aggregate]: ../test/Portia.Communications.Tests/Recovery/ShopReceipt.cs
[Account feature tests]: ../example/test/Acme.Accounts.Core.Tests/AccountFeatureTests.cs
[Accounts host tests]: ../example/test/Acme.Accounts.Functional.Tests/AccountHostTests.cs
[Validation authority]: validation-authority.md
[Executable reservation race]: ../test/Portia.Tests/Processing/ValidationAuthorityTests.cs
[Projection preflight]: ../example/src/Acme.Accounts.Core/Features/Transactions/Handlers/WithdrawFundsHandler.cs
[Ledger race]: ../example/test/Acme.Accounts.Core.Tests/TransactionFeatureTests.cs
[Accounts storage]: ../example/src/Acme.Accounts.Host/Persistence/AccountsStorage.cs
[HTTP routes]: ../example/src/Acme.Accounts.Host.Api/Program.cs#L32
[Deposit handler]: ../example/src/Acme.Accounts.Core/Features/Transactions/Handlers/DepositFundsHandler.cs#L7
[Posting service]: ../example/src/Acme.Accounts.Core/Features/Transactions/Execution/TransactionPosting.cs#L20
[Balance period]: ../example/src/Acme.Accounts.Core/Features/Transactions/Aggregates/BalancePeriod.cs#L29
[Exact deposit retry]: ../example/test/Acme.Accounts.Core.Tests/TransactionFeatureTests.cs#L23
[Commit during denied admission]: ../example/test/Acme.Accounts.Core.Tests/TransactionFeatureTests.cs#L53
[Authoritative ledger race]: ../example/test/Acme.Accounts.Core.Tests/TransactionFeatureTests.cs#L85
[Empty stream after advisory shortfall]: ../example/test/Acme.Accounts.Core.Tests/TransactionFeatureTests.cs#L173
[Unconfirmed balance]: ../example/test/Acme.Accounts.Core.Tests/TransactionFeatureTests.cs#L146
[Bounded histories]: ../example/test/Acme.Accounts.Core.Tests/AccountFeatureTests.cs#L52
[Period rollover]: ../example/test/Acme.Accounts.Core.Tests/TransactionFeatureTests.cs#L504
[Lost response and reconciliation]: ../example/test/Acme.Accounts.Core.Tests/TransactionFeatureTests.cs#L247
[Unknown HTTP commit]: ../example/test/Acme.Accounts.Functional.Tests/AccountHostTests.cs#L199
