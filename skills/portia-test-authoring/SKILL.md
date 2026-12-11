---
name: portia-test-authoring
description: Author, structure, fake, run, and report Portia application tests and their expected outcomes. Use when writing AAA tests, choosing NSubstitute vs. scenario fakes, asserting replay or rollback, or running test suites; use portia-test-design to choose boundaries or split test projects.
license: Apache-2.0
---

# Author a Portia test

Choose the boundary with the [test-design skill](../portia-test-design/SKILL.md). Name the business
promise and assert the observable result, not the implementation mechanism. Use the application's
existing scenario helpers and test conventions before adding substitutes or low-level fixtures.

Use the component-specific skills to identify what must be asserted: state and replay for
aggregates, caller/operation outcomes for commands, payload and schema for events, freshness
and absence for queries, atomic progress for projectors, or effect reconciliation for reactors.

## Completion criteria

The test is complete only after it proves the selected failure at the chosen boundary and fails on
the old behavior for the expected reason. Its AAA sections, observable assertions, fixture choice,
focused command, and unexecuted dependencies are explicit.

## Decide whether to use NSubstitute

1. Use a fresh substitute for an application-owned interface when you need a controlled answer or
   need to observe an outgoing effect. For example, script a missing row from a read port or a lost
   reply from a gateway. Match consequential arguments, such as tenant, resource, and operation ID.
   Assert the observed result first. Use `Received` or `DidNotReceive` when sending or withholding
   the effect is part of the contract. Check an exact call count only when that count matters.
2. Use a small stateful fake when several operations must see the same changing state. Use Portia's
   built-in scenario support where it already supplies that seam. For example, use
   `ReactorScenario.RespondTo` to script a participant reply and `SentDispatches` to inspect the
   outgoing request and context.
3. Keep the decision owner and the boundary being proved real. Replace a narrow read or gateway
   port in the composed fixture while keeping the registered request bus, authorizer, and handler
   for a request test. Exercise native storage and provider delivery through the adapter itself.

## Build the test

- Use `// Arrange`, `// Act`, and `// Assert` in that order. Seed explicit identities and history in
  Arrange. Invoke the behavior under test in Act. Capture expected exceptions with
  `Record.Exception` or `Record.ExceptionAsync` there, then assert their type and relevant details.
  For a regression, run the new test against the old behavior and confirm the expected failure
  before making the fix.
- Name tests `Should<Outcome>Given<State>[When<Action>]`. Name unit and scenario tests after the
  observable result and the state that makes it meaningful.
- For a cross-owner decision, make advisory preflight pass and arrange a committed refusal from
  the participant. Assert pending before resolution and the resulting rejection, compensation, or
  intervention after it. Replay under the same business ID and assert one committed outcome.
- Test repeated actions that remain legal after a terminal decision when they can grow history.
  Assert the append bound as well as the resulting state. For a replayable workflow, interrupt
  after each relevant committed effect and compare the replayed intent. Use the receiving owner
  to prove durable deduplication.
- For provider cases, use the production registration, schema, and write policy. Give each test
  isolated data. Use `Cntryl.Portia.Testing.Fitz` or `Cntryl.Portia.Testing.Cassie` for those
  providers, or an application fixture for another backend. Run `ProjectionStoreConformance`
  against a new projection adapter's actual backend. For a high-fan-out projection, exercise a
  batch near its supported limit, including unchanged rows. Verify affected writes, the saved
  checkpoint, and recovery through the same provider.
- Use `ApplicationFixture.RunUntilIdleAsync` for in-memory processing with the relevant tenants.
  For hosted tests, wait for processor progress with a bounded fence and assert the final business
  outcome separately. A fence only covers captured source input. Use `PortiaTest.WaitForOutcomeAsync`
  when a later event or write completes the journey.

## Good examples — one test per guarantee

- **Deposit amount.** Use `AggregateScenario<Transaction>` for a new transaction and try to post
  zero. Assert validation failure and an empty pending event list. Add a request bus test when
  the behavior depends on authorization, guard order, or how the handler chooses what commits.
- **Protected balance.** Substitute `IAccountReadRepository` with a known balance and send
  `GetAccount` through the registered request bus. Assert the result for an authorized actor.
  In a separate denied case, assert the denial and that no protected read occurred. Keep the
  authorizer real in both cases.
- **Atomic projection.** Through the real relational adapter, reject the checkpoint update after
  staging a balance change. Read from outside that transaction and assert that both the row and
  checkpoint keep their prior values. For recovery after a lost commit reply, verify that resuming
  from the committed checkpoint applies each posting once.

## Bad examples — replacing the proof

- A test calls a request handler directly and claims tenant authorization works. Dispatch with
  `ApplicationFixture` and assert that tenant authorization rejects the
  request before the protected read.
- A test scripts a SQL client to return filtered rows and claims the repository's tenant predicate
  and ordering work. Seed cross-tenant rows with tied sort values in the real provider and assert
  the returned page and continuation.

## Run and report the appropriate suite

Run the focused test first, then its owning project. With `Microsoft.Testing.Platform`, target one
test or project directly and keep service-free runs separate from provider-backed suites:

```sh
dotnet test --project path/to/App.Core.Tests.csproj -c Release \
  --filter-method "Namespace.TestClass.ShouldExpectedOutcomeGivenState"
```

Use `--filter-class`, `--filter-namespace`, or `--filter-trait` / `--filter-not-trait` for broader
selections without mixing simple MTP filters with VSTest/query filters. Run integration or
functional projects with their declared services and connection settings when the change crosses
provider or host boundaries. Treat a missing service or endpoint as a setup failure rather than a
passing or skipped check, and report every boundary that could not run.

## Evidence to produce

Report the RED failure before implementation, the focused GREEN run, and the observable outcome
after the relevant retry, rollback, replay, or denial. Name every boundary that was not exercised
and the missing provider, host, or configuration that prevents the check.
