---
name: portia-testing
description: Design, organize, or review Portia application tests. Use to split test projects by feature or dependency, choose unit tests, NSubstitute, Portia scenarios or provider tests, and diagnose missing provider setup.
license: Apache-2.0
---

# Test a Portia application

Name the business promise, who owns the decision, and what a caller, event reader, or operator
can observe. Find the application's registered entry point and nearest test. Use the application's
Portia version and test conventions. Add another test at a higher boundary when that boundary
introduces a distinct way to break the promise.
[Testing guide and packages](https://github.com/cntryl/portia/blob/main/docs/testing.md)

## Choose the boundary that can fail the test

| What can break? | Test to write | What proves it? |
| --- | --- | --- |
| Pure policy, value validation, or an aggregate transition. | Unit test of the real function or value object. Use `AggregateScenario<T>` when the decision depends on replayed facts or chooses what to commit. | Assert the decision, state, and expected event or absence of an append. |
| An application rule fails through dispatch, or a processor applies the wrong fact or effect. | Service-free component test. Use `ApplicationFixture` with the real feature registration and explicit actor, `ProjectorScenario` for a derived row, or `ReactorScenario` for a requested effect. | Assert the caller's result and committed facts, the derived model, or the outgoing operation and its stable identity. For authorization or guards, drive the request bus. |
| The backend can change the answer. | Provider integration test through the actual adapter against disposable real Fitz, Cassie, or the application's provider. | Assert native filters, ordering, constraints, transaction visibility, rollback, checkpoint recovery, or delivery behavior, whichever the change relies on. |
| Routing, credentials, dependency registration, or coordination between API and Worker can change the answer. | Functional test through the real entry point with `PortiaXunitFixture` and the resources needed for that boundary. Use `StartWebHostAsync` for HTTP, `StartHostAsync` for workers, or `McpScenario` for MCP. | Assert what the caller sees and the resulting committed fact. Use the real credential path when testing authentication. |

## Organize test projects by feature and dependency

Start a small app with `{App}.Core.Tests`. Split on one of these boundaries when it changes what
a developer builds or which resources the suite needs.

- **Feature ownership.** When a focused edit rebuilds substantial unrelated test code, give a
  cohesive feature its own runnable project, such as `{App}.Core.Features.{Feature}.Tests`. Keep
  cross-feature behavior and smaller features in Core.Tests. Preserve production folder and
  namespace structure. The test projects can share one production Core assembly.
- **Execution requirements.** Give provider-backed, hosted, or runtime-specific tests their own
  project when the ordinary build should omit those dependencies. For example, separate an
  in-memory HTTP suite from native API/Worker journeys that need Cassie and Fitz.

### Keep the dependency graph small

1. Keep single-suite builders and test data local. Extract shared fixtures and fakes to a test-only
   class library when multiple suites use them. Set `IsTestProject=false` and `OutputType=Library`.
   Use `{App}.Core.Testing` for common in-memory support and a narrower library for providers or
   hosts. Keep fixture data with its owner. Point runnable suites at production and support
   libraries. Shared support compiles once per build configuration.
2. Check transitive references as well as direct ones. If a fixture library imports an unrelated
   adapter, every suite that references it inherits that dependency. Move the adapter-specific
   fixtures and packages closer to their callers. Use `test/Directory.Build.props` for common
   conventions, and add runner and provider packages to the projects that use them.
3. Register each runnable project in the full solution and its CI lane. Use `dotnet test --project`
   for focused work and solution filters (`.slnf`) or explicit project lists for lane builds.
   Keep the provider-backed project out of a lane that should build without the provider. An
   xUnit trait filters execution within a built assembly, so a lane that includes a mixed
   assembly still restores and compiles that assembly.

Example layout for a larger app with a separate provider-backed API suite.

```text
test/
  Shop.Core.Tests/                    # Cross-feature and smaller Core cases
  Shop.Core.Features.Orders.Tests/    # Service-free order tests
  Shop.Core.Testing/                  # Common Core fixtures and fakes
  Shop.Adapters.Cassie.Tests/         # Real Cassie repository tests
  Shop.Host.Api.Tests/                # HTTP and host tests using test providers
  Shop.Host.Api.Native.Tests/         # Real-provider API/Worker journeys
  Shop.Host.Api.Testing/              # Fixtures shared by both API suites
```

### Verify a split before calling it complete

- Move tests separately from behavior changes. Preserve assembly fixture registration,
  copied test data, and targeted `InternalsVisibleTo` declarations for the new assemblies.
- Use `dotnet msbuild <project> -getItem:Compile,ProjectReference` to check which source files
  and direct references each project picks up. Follow those references to check which shared
  projects pull in provider or host packages. Confirm each moved test source has one runnable
  owner, including files linked by MSBuild. Record any intentional multi-runtime coverage.
- Compare test discovery before and after the move. With Microsoft.Testing.Platform, use
  `dotnet test --project <project> --list-tests`. Run the affected lanes from fresh build outputs
  to verify tests and fixtures still work. Keep the application's normal analyzer checks in the
  full validation build.
- For a speed claim, compare the same test-only edit, a shared Core edit, and a clean build with
  the same SDK and analyzer settings. Report focused and full build results separately. A
  shared Core edit can still rebuild all test projects that depend on it.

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
   [Worked NSubstitute query](https://github.com/cntryl/portia/blob/main/docs/testing.md#requests)

## Build the test

- Use `// Arrange`, `// Act`, and `// Assert` in that order. Seed explicit identities and history in
  Arrange. Invoke the behavior under test in Act. Capture expected exceptions with
  `Record.Exception` or `Record.ExceptionAsync` there, then assert their type and relevant details.
  For a regression, run the new test against the old behavior and confirm the expected failure
  before making the fix.
- For a cross-owner decision, make advisory preflight pass and arrange a committed refusal from
  the participant. Assert pending before resolution and the resulting rejection, compensation, or
  intervention after it. Replay under the same business ID and assert one committed outcome.
  [Reservation race test](https://github.com/cntryl/portia/blob/main/test/Portia.Tests/Operations/OperationalValidationAuthorityTests.cs#L142)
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
  [Provider isolation and host fixtures](https://github.com/cntryl/portia/blob/main/docs/parallel-integration-testing.md)

## Good examples — one test per guarantee

- **Deposit amount.** Use `AggregateScenario<Transaction>` for a new transaction and try to post
  zero. Assert validation failure and an empty pending event list. Add a request bus test when
  the behavior depends on authorization, guard order, or how the handler chooses what commits.
  [Accounts aggregate test](https://github.com/cntryl/portia/blob/main/example/test/Acme.Accounts.Core.Tests/AccountFeatureTests.cs#L343)
- **Protected balance.** Substitute `IAccountReadRepository` with a known balance and send
  `GetAccount` through the registered request bus. Assert the result for an authorized actor.
  In a separate denied case, assert the denial and that no protected read occurred. Keep the
  authorizer real in both cases.
- **Atomic projection.** Through the real PostgreSQL adapter, reject the checkpoint update after
  staging a balance change. Read from outside that transaction and assert that both the row and
  checkpoint keep their prior values. For recovery after a lost commit reply, verify that resuming
  from the committed checkpoint applies each posting once.
  [Accounts rollback test](https://github.com/cntryl/portia/blob/main/example/test/Acme.Accounts.Integration.Tests/PostgresProjectionTests.cs#L80) ·
  [Lost commit reply test](https://github.com/cntryl/portia/blob/main/example/test/Acme.Accounts.Integration.Tests/PostgresProjectionTests.cs#L144)

## Bad examples — replacing the proof

- A test calls a request handler directly and claims tenant authorization works. Dispatch with
  `ApplicationFixture` and assert that tenant authorization rejects the
  request before the protected read.
- A test scripts a SQL client to return filtered rows and claims the repository's tenant predicate
  and ordering work. Seed cross-tenant rows with tied sort values in the real provider and assert
  the returned page and continuation.
- A large suite adds feature folders and a test-name filter to speed up compilation. Put the
  feature in its own project and target that project so unrelated test files stay out of the build.
- A common in-memory fixture library pulls in Cassie so a few suites can lease databases. Move
  that fixture and its package reference to Cassie-specific support used by those suites.

## Run and report the appropriate suite

Run the focused test, then its project. In consuming apps, run the relevant Core test project for
service-free work. Run integration or functional projects with their declared resources when the
change crosses those boundaries. Use the repository's runner and provider traits.

In the Portia repository, use this service-free check from the root.

```sh
dotnet test --solution Portia.slnx -c Release \
  --filter-not-trait Category=BrokerIntegration --filter-not-trait Category=StorageIntegration \
  --filter-not-trait Category=CassieIntegration --filter-not-trait Category=DurabilityIntegration
```

A full `dotnet test` also selects provider cases. For endpoint-based suites, start the relevant
Compose services and set their test configuration. The Portia storage and communications suites
use Sqrzl and `PORTIA_S3_TEST_ENDPOINT`. The Cassie lane uses Cassie and Fitz with
`CASSIE_TEST_CONNECTION_STRING` and `FITZ_TEST_ENDPOINT`. Some other fixtures provision their own
containers. Identify a missing service or endpoint as a setup failure, then run the provider case
after setup. Report which boundary was exercised and which checks could not run.
[Portia provider setup](https://github.com/cntryl/portia/blob/main/CONTRIBUTING.md#provider-and-host-tests)
