using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using AccountProjector = Cntryl.Portia.CassieAccountFixtures.AccountProjector;
using AccountRepository = Cntryl.Portia.CassieAccountFixtures.AccountRepository;
using Database = Cntryl.Portia.CassieAccountFixtures.Database;

namespace Cntryl.Portia;

/// <summary>Qualifies the operator journey through real Fitz effects, worker ownership, and Cassie projection.</summary>
[Collection(FitzBrokerCollectionDefinition.Name)]
[Trait("Category", "CassieIntegration")]
public sealed partial class OperationalJourneyIntegrationTests(FitzBrokerFixture broker)
{
    const string Agent = "agent";
    const string Operator = "operator";
    const string Previewer = "previewer";
    const string ActorHeader = "X-Test-Actor";
    const string PrivateFailure = "operator-journey-private-provider-detail";

    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>HTTP approval and MCP recovery act on the same persisted, fenced processor journal.</summary>
    [Fact]
    public async Task ShouldVerifyFencedRecoveryGivenOneFitzJournalAndBothOperatorSurfaces()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var client = await broker.CreateClientAsync();
        var events = new FitzEventStore(client.Stream, TestJson.DomainSerializer(new DomainEventTypeCatalog()
            .Register<ValueChanged>(1, "test.value.changed")));
        var realm = "operations-" + Uuid.CreateVersion4();
        var control = new JourneyControl(EventStreamPattern.ForPattern(realm, "source"));
        var target = new OperationalTarget("journey", control.Pattern.ToString(), OperationalScope.Global);
        var route = $"kv://{realm}/portia/checkpoints";
        var clock = new JourneyClock();
        var aggregate = Uuid.CreateVersion4();
        DomainEvent[] source = [new ValueChanged(100), new ValueChanged(200)];

        for (var i = 0; i < source.Length; i++)
        {
            source[i].AttachMetadata(new DomainEventMetadata(Uuid.CreateVersion4(), aggregate, (ulong)i + 1,
                DateTimeOffset.UtcNow));
        }

        await events.AppendAsync(new EventStreamAddress(realm, "source", aggregate.ToString()), 0, source, ct);
        var sourceTail = await events.GetTailCursorAsync(control.Pattern, ct);
        await using var admin = OperationsHost(client, route, clock);
        await admin.StartAsync(ct);
        using var agentHttp = HttpClientFor(admin, Agent);
        using var previewerHttp = HttpClientFor(admin, Previewer);
        using var operatorHttp = HttpClientFor(admin, Operator);
        await using var agent = await ConnectAsync(agentHttp, ct);
        await using var previewer = await ConnectAsync(previewerHttp, ct);
        var journal = admin.Services.GetRequiredService<IOperationalStore>();
        var checkpoints = admin.Services.GetRequiredService<IProjectionCheckpointStore>();

        // Act
        var blocked = await RunWorkerAsync(client, events, control, route, async worker =>
        {
            await WaitAsync(async () => (await journal.ReadAsync(target, ct))?.Block is not null, ct);
            await control.IndependentProgress.Task.WaitAsync(TimeSpan.FromSeconds(15), ct);
            var issues = await CallAsync(agent, "list_issues", target, ct);
            var issue = Assert.Single(ReadResult<OperationalProcessorState[]>(issues));
            var trace = await CallAsync(agent, "trace_causality", target, ct, attemptId: issue.Block!.AttemptId);
            var before = control.Invocations;
            var canRun = !worker.ExecuteTask!.IsCompleted;

            var revocable = ReadResult<RepairPlan>(await CallAsync(previewer, "preview_repair", target, ct));
            var unapproved = await CallAsync(agent, "execute_repair", target, ct, planId: revocable.Id);
            var delegatedDenial = await ChangeApprovalAsync(agentHttp, target, revocable.Id, "approve", ct);
            var separationDenial = await ChangeApprovalAsync(previewerHttp, target, revocable.Id, "approve", ct);
            var approval = await ChangeApprovalAsync(operatorHttp, target, revocable.Id, "approve", ct);
            var revoked = await ChangeApprovalAsync(operatorHttp, target, revocable.Id, "revoke", ct);
            var revokedExecution = await CallAsync(agent, "execute_repair", target, ct, planId: revocable.Id);

            var expiring = ReadResult<RepairPlan>(await CallAsync(agent, "preview_repair", target, ct));
            var expiringApproval = await ChangeApprovalAsync(operatorHttp, target, expiring.Id, "approve", ct);
            clock.Advance(expiring.ExpiresAt - clock.GetUtcNow() + TimeSpan.FromSeconds(1));
            var expiredExecution = await CallAsync(agent, "execute_repair", target, ct, planId: expiring.Id);

            var stalePlan = ReadResult<RepairPlan>(await CallAsync(agent, "preview_repair", target, ct));
            var staleApproval = await ChangeApprovalAsync(operatorHttp, target, stalePlan.Id, "approve", ct);
            var observed = ReadResult<OperationalProcessorState>(await CallAsync(agent, "inspect_processor", target, ct));
            return new
            {
                Issues = issues,
                Issue = issue,
                Trace = trace,
                Invocations = before,
                WorkerContinues = canRun,
                Revocable = revocable,
                DelegatedDenial = delegatedDenial,
                SeparationDenial = separationDenial,
                Unapproved = unapproved,
                Approval = approval,
                Revocation = revoked,
                RevokedExecution = revokedExecution,
                ExpiringApproval = expiringApproval,
                ExpiredExecution = expiredExecution,
                StalePlan = stalePlan,
                StaleApproval = staleApproval,
                Observed = observed,
                Checkpoint = await checkpoints.LoadAsync(target.Identity, ct),
                Effects = await ReadEffectsAsync(events, realm, ct),
                InvocationsAfterDenials = control.Invocations
            };
        }, ct);

        var recovered = await RunWorkerAsync(client, events, control, route, async _ =>
        {
            await WaitAsync(async () => await journal.ReadAsync(target, ct) is { Block: not null } state
                                         && state.OwnerSession != blocked.Issue.OwnerSession, ct);
            var successor = (await journal.ReadAsync(target, ct))!;
            var staleWrite = await journal.CompareExchangeAsync(successor with { Revision = successor.Revision + 1 },
                successor.Revision, blocked.Issue.OwnerSession, ct);
            var stalePlanStillLive = blocked.StalePlan.ExpiresAt > clock.GetUtcNow();
            var staleExecution = await CallAsync(agent, "execute_repair", target, ct, planId: blocked.StalePlan.Id);
            var unrepaired = ReadResult<OperationalProcessorState>(await CallAsync(agent, "inspect_processor", target, ct));
            var before = control.Invocations;
            var checkpoint = await checkpoints.LoadAsync(target.Identity, ct);
            var effects = await ReadEffectsAsync(events, realm, ct);

            var plan = ReadResult<RepairPlan>(await CallAsync(agent, "preview_repair", target, ct));
            var approval = await ChangeApprovalAsync(operatorHttp, target, plan.Id, "approve", ct);
            control.Fail = false;
            var queued = ReadResult<OperationalRepair>(await CallAsync(agent, "execute_repair", target, ct, planId: plan.Id));
            await WaitAsync(async () => ReadResult<OperationalRepair>(
                await CallAsync(agent, "verify_repair", target, ct, planId: plan.Id)).Status == "committed", ct);
            return new
            {
                StaleWrite = staleWrite,
                StalePlanStillLive = stalePlanStillLive,
                StaleExecution = staleExecution,
                Unrepaired = unrepaired,
                Plan = plan,
                Approval = approval,
                InitialRepair = queued,
                InvocationsBeforeApproval = before,
                CheckpointBeforeApproval = checkpoint,
                EffectsBeforeApproval = effects
            };
        }, ct);

        await using var freshClient = await broker.CreateClientAsync();
        await using var freshAdmin = OperationsHost(freshClient, route, clock);
        await freshAdmin.StartAsync(ct);
        using var freshHttp = HttpClientFor(freshAdmin, Agent);
        await using var freshAgent = await ConnectAsync(freshHttp, ct);
        var verification = ReadResult<OperationalRepair>(
            await CallAsync(freshAgent, "verify_repair", target, ct, planId: recovered.Plan.Id));
        var duplicate = ReadResult<OperationalRepair>(
            await CallAsync(freshAgent, "execute_repair", target, ct, planId: recovered.Plan.Id));
        var final = ReadResult<OperationalProcessorState>(await CallAsync(freshAgent, "inspect_processor", target, ct));
        var confirmed = await freshAdmin.Services.GetRequiredService<IProjectionCheckpointStore>()
            .LoadAsync(target.Identity, ct);

        await using var database = await Database.OpenAsync();
        var identity = new CheckpointIdentity("AccountProjector", EventStreamPattern.ForPattern(realm, "accounts"));
        await using var accounts = new AccountRepository(database);
        _ = await new ProjectorRunner(events).RunAsync(ProjectorDispatch<AccountProjector>.Create(
                new AccountProjector(accounts), accounts, identity),
            await accounts.LoadCheckpointAsync(identity, ct), ct: ct);
        var committedEffects = await ReadEffectsAsync(events, realm, ct);

        // Assert
        var failedAttempt = Assert.Single(blocked.Issue.Attempts);
        Assert.Equal(2, failedAttempt.Sources.Count);
        Assert.Equal("failed", failedAttempt.Outcome);
        var traced = ReadResult<OperationalAttempt>(blocked.Trace);
        Assert.Equal(failedAttempt.Id, traced.Id);
        var failure = Assert.IsType<OperationalFailureDetail>(traced.FailureDetail);
        Assert.Equal(typeof(InvalidOperationException).FullName, failure.ExceptionType);
        Assert.Null(failure.Message);
        Assert.DoesNotContain(PrivateFailure, ToolText(blocked.Trace), StringComparison.Ordinal);
        Assert.DoesNotContain(PrivateFailure, ToolText(blocked.Issues), StringComparison.Ordinal);
        Assert.Equal(failure, failedAttempt.FailureDetail);
        Assert.True(blocked.WorkerContinues);
        Assert.Null(control.LastException);

        AssertDeniedOrStale(blocked.Unapproved);
        Assert.Equal(HttpStatusCode.Forbidden, blocked.DelegatedDenial.Status);
        Assert.Equal(HttpStatusCode.Forbidden, blocked.SeparationDenial.Status);
        Assert.Equal(TestAttribution(Previewer), blocked.Revocable.PreviewedBy);
        Assert.Equal(HttpStatusCode.OK, blocked.Approval.Status);
        var accepted = Assert.IsType<RepairApproval>(blocked.Approval.Approval);
        Assert.Equal(blocked.Revocable.Id, accepted.PlanId);
        Assert.Equal(TestAttribution(Operator), accepted.Actor);
        Assert.Equal(HttpStatusCode.NoContent, blocked.Revocation.Status);
        Assert.Contains(accepted with { Revoked = true }, blocked.Observed.Approvals);
        AssertDeniedOrStale(blocked.RevokedExecution);
        Assert.Equal(HttpStatusCode.OK, blocked.ExpiringApproval.Status);
        AssertDeniedOrStale(blocked.ExpiredExecution);
        Assert.Equal(HttpStatusCode.OK, blocked.StaleApproval.Status);
        Assert.Empty(blocked.Observed.Repairs);
        Assert.Equal(ProjectionCheckpoint.Start, blocked.Checkpoint);
        Assert.Equal(2, blocked.Invocations);
        Assert.Equal(blocked.Invocations, blocked.InvocationsAfterDenials);
        var originalEffect = Assert.Single(blocked.Effects);

        Assert.False(recovered.StaleWrite);
        Assert.True(recovered.StalePlanStillLive);
        AssertDeniedOrStale(recovered.StaleExecution);
        Assert.NotEqual(blocked.Issue.OwnerSession, recovered.Unrepaired.OwnerSession);
        Assert.Equal(blocked.Issue.Block, recovered.Unrepaired.Block);
        Assert.Empty(recovered.Unrepaired.Repairs);
        Assert.Equal(failedAttempt.Id, Assert.Single(recovered.Unrepaired.Attempts).Id);
        Assert.Equal(blocked.Checkpoint, recovered.CheckpointBeforeApproval);
        Assert.Equal(blocked.Invocations, recovered.InvocationsBeforeApproval);
        Assert.Equal(originalEffect.Event.Metadata.EventId,
            Assert.Single(recovered.EffectsBeforeApproval).Event.Metadata.EventId);

        Assert.Equal(HttpStatusCode.OK, recovered.Approval.Status);
        Assert.Contains(Assert.IsType<RepairApproval>(recovered.Approval.Approval), final.Approvals);
        Assert.Equal(failedAttempt.Id, recovered.Plan.FailedAttemptId);
        Assert.Equal("queued", recovered.InitialRepair.Status);
        Assert.Equal(recovered.InitialRepair.Id, verification.Id);
        Assert.Equal(recovered.Plan.Id, verification.PlanId);
        Assert.Equal(TestAttribution(Agent), verification.RequestedBy);
        Assert.Equal("committed", verification.Status);
        Assert.Equal(verification, duplicate);
        Assert.Equal(verification, Assert.Single(final.Repairs));
        Assert.Equal(sourceTail, confirmed.Cursor);
        Assert.Equal(confirmed.Cursor.Value, verification.Checkpoint);
        Assert.Null(final.Block);
        var replay = Assert.Single(final.Attempts, attempt => attempt.Id == verification.AttemptId);
        Assert.Equal("committed", replay.Outcome);
        Assert.Equal(recovered.Unrepaired.OwnerSession, replay.OwnerSession);
        Assert.Equal(failedAttempt.Sources, replay.Sources);
        Assert.Equal(4, control.Invocations);
        Assert.Equal(2, committedEffects.Count);
        Assert.Equal(2, committedEffects.Select(effect => effect.Event.Metadata.EventId).Distinct().Count());
        Assert.Contains(committedEffects, effect => effect.Event.Metadata.EventId == originalEffect.Event.Metadata.EventId);

        foreach (var effect in committedEffects)
        {
            var model = await accounts.GetAsync(identity, effect.Event.Metadata.AggregateId.ToString(), ct);
            Assert.Equal(((ValueChanged)effect.Event).Value, model!.BalanceCents);
        }
    }

    static async Task<T> RunWorkerAsync<T>(
        FitzClient client,
        IEventStore events,
        JourneyControl control,
        string route,
        Func<PortiaWorkloadService, Task<T>> act,
        CancellationToken ct
    )
    {
        var services = new ServiceCollection();
        services.AddSingleton(events);
        services.AddSingleton(control);
        services.AddPortia().AddFitz(client, fitz => fitz.DisableRequestWorkers()
                .UseFleet(new FleetRunOptions
                { MembershipSelector = $"lease://{control.Pattern.Realm}/portia-members/*" }).UseOperations(route))
            .AddReactor<JourneyReactor>("journey", control.Pattern,
                options =>
                {
                    options.FailureAttemptLimit = 1;
                    options.PollInterval = TimeSpan.FromMilliseconds(10);
                })
            .AddReactor<IndependentReactor>("independent", control.Pattern,
                options => options.PollInterval = TimeSpan.FromMilliseconds(10))
            .AddWorkers();
        await using var provider = services.BuildServiceProvider();
        var worker = provider.GetServices<IHostedService>().OfType<PortiaWorkloadService>().Single();
        await provider.GetRequiredService<PortiaDependencyStartup>().RunOrJoinAsync(ct);
        await worker.StartAsync(ct);

        try
        {
            return await act(worker);
        }
        finally
        {
            await worker.StopAsync(ct);
        }
    }

    static WebApplication OperationsHost(FitzClient client, string route, TimeProvider clock)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Configuration["PORTIA_SYSTEM_ADMIN_ROLE"] = TestOperationalAuthorizer.AdministratorRole;
        builder.Services.AddSingleton(clock);
        builder.Services.AddSingleton<IOperationalAuthorizer, TestOperationalAuthorizer>();
        builder.Services.AddPortia()
            .AddFitz(client, fitz => fitz.DisableRequestWorkers()
                .UseOperations(route, options => options.RequireDifferentRepairApprover = true))
            .AddAdminMcpHttp();
        var app = builder.Build();
        app.Use((context, next) =>
        {
            var actor = context.Request.Headers[ActorHeader].ToString();

            if (actor is Agent or Previewer or Operator)
            {
                var principal = TestOperationalAuthorizer.AdministratorActor(approval: actor != Agent);
                var identity = (ClaimsIdentity)principal.Identity!;
                identity.RemoveClaim(identity.FindFirst(ClaimTypes.NameIdentifier)!);
                identity.AddClaim(new Claim(ClaimTypes.NameIdentifier, actor, ClaimValueTypes.String,
                    TestAttribution(actor).Issuer));
                context.User = principal;
            }

            return next(context);
        });
        app.MapPortiaAdminMcp().AllowAnonymous();
        app.MapPortiaRepairApprovals().AllowAnonymous();
        return app;
    }

    static ActorAttribution TestAttribution(string actor) => new(actor, "operator-journey");

    static HttpClient HttpClientFor(WebApplication host, string actor)
    {
        var client = host.GetTestClient();
        client.DefaultRequestHeaders.Add(ActorHeader, actor);
        return client;
    }

    static Task<McpClient> ConnectAsync(HttpClient http, CancellationToken ct) => McpClient.CreateAsync(
        new HttpClientTransport(new HttpClientTransportOptions { Endpoint = new Uri(http.BaseAddress!, "/admin/mcp") }, http, null),
        cancellationToken: ct);

    static ValueTask<CallToolResult> CallAsync(
        McpClient client,
        string tool,
        OperationalTarget target,
        CancellationToken ct,
        Guid? planId = null,
        Guid? attemptId = null
    )
    {
        var arguments = new Dictionary<string, object?>
        {
            ["scope"] = new Dictionary<string, object?> { ["tenant"] = target.Scope.Tenant },
            ["target"] = target
        };

        if (planId is { } plan)
            arguments["planId"] = plan;

        if (attemptId is { } attempt)
            arguments["attemptId"] = attempt;

        return client.CallToolAsync(tool, arguments, cancellationToken: ct);
    }

    static T ReadResult<T>(CallToolResult result) where T : class
    {
        var payload = ToolText(result);
        Assert.False(result.IsError, payload);
        return Assert.IsType<T>(JsonSerializer.Deserialize<T>(payload, Json));
    }

    static string ToolText(CallToolResult result) =>
        Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text;

    static void AssertDeniedOrStale(CallToolResult result)
    {
        Assert.True(result.IsError);
        Assert.Equal("Operational request denied or stale. Supply an authorized exact scope and current recorded identifiers.",
            ToolText(result));
    }

    static async Task<(HttpStatusCode Status, RepairApproval? Approval)> ChangeApprovalAsync(
        HttpClient client,
        OperationalTarget target,
        Guid planId,
        string action,
        CancellationToken ct
    )
    {
        using var response = await client.PostAsJsonAsync($"/admin/repairs/{planId}/{action}", target, ct);
        var approval = response.StatusCode == HttpStatusCode.OK
            ? await response.Content.ReadFromJsonAsync<RepairApproval>(ct)
            : null;
        return (response.StatusCode, approval);
    }

    static async Task<List<DomainEventRecord>> ReadEffectsAsync(FitzEventStore events, string realm, CancellationToken ct)
    {
        var results = new List<DomainEventRecord>();

        await foreach (var record in events.ReadAsync(EventStreamPattern.ForPattern(realm, "accounts"),
                           EventCursor.Start, ct))
        {
            results.Add(record);
        }

        return results;
    }

    static async Task WaitAsync(Func<Task<bool>> ready, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));

        while (!await ready())
            await Task.Delay(10, timeout.Token);
    }

    sealed class JourneyClock : TimeProvider
    {
        long _offset;

        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UtcNow.AddTicks(Interlocked.Read(ref _offset));

        internal void Advance(TimeSpan duration) => Interlocked.Add(ref _offset, duration.Ticks);
    }

    internal sealed class JourneyControl(EventStreamPattern pattern)
    {
        internal EventStreamPattern Pattern { get; } = pattern;
        internal volatile bool Fail = true;
        internal int Invocations;
        internal Exception? LastException;

        internal TaskCompletionSource IndependentProgress { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    // A batch reactor: one durable attempt covers every event in the committed batch.
    internal sealed class JourneyReactor(IEventStore events, JourneyControl control) : IBatchReactorHandler<ValueChanged>
    {
        public async ValueTask<Result> HandleAsync(IReadOnlyList<IReactorContext<ValueChanged>> contexts, CancellationToken ct)
        {
            foreach (var context in contexts)
            {
                var result = await ReactAsync(context, ct);

                if (!result.IsSuccess)
                    return result;
            }

            return Result.Success;
        }

        async ValueTask<Result> ReactAsync(IReactorContext<ValueChanged> context, CancellationToken ct)
        {
            Interlocked.Increment(ref control.Invocations);

            if (context.Trigger.Value == 200 && control.Fail)
                throw new InvalidOperationException(PrivateFailure);

            try
            {
                var effect = context.CreateEffectId("account");
                var stream = new EventStreamAddress(context.Source.Stream.Realm, "accounts", effect.ToString());

                await foreach (var existing in events.ReadAsync(stream, 0, ct))
                {
                    Assert.Equal(context.Trigger.Value, Assert.IsType<ValueChanged>(existing.Event).Value);
                    return Result.Success;
                }

                var change = new ValueChanged(context.Trigger.Value);
                change.AttachMetadata(new DomainEventMetadata(effect, effect, 1, context.StartedAt,
                        context.CorrelationId, context.CauseId)
                { ExecutionId = context.ExecutionId, Actor = ActorAttribution.FromPrincipal(context.Actor) });
                await events.AppendAsync(stream, 0, [change], ct);
                return Result.Success;
            }
            catch (Exception ex)
            {
                control.LastException = ex;
                throw;
            }
        }
    }

    internal sealed class IndependentReactor(JourneyControl control) : IReactorHandler<ValueChanged>
    {
        public ValueTask<Result> HandleAsync(IReactorContext<ValueChanged> context, CancellationToken ct)
        {
            if (context.Trigger.Value == 200)
                control.IndependentProgress.TrySetResult();

            return ValueTask.FromResult(Result.Success);
        }
    }
}
