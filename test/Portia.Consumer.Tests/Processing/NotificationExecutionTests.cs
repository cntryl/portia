using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;

namespace Cntryl.Portia.Consumer;

public sealed class NotificationExecutionTests
{
    [Fact]
    public async Task ShouldProduceStableDefinitionWithoutTraceContextGivenEnsuredSchedule()
    {
        // Arrange
        static async Task<(string Route, byte[] Body)> EnsureAsync()
        {
            var wire = new Wire();
            using var activity = new Activity("host-start").Start();
            _ = await new FitzRequestScheduler(wire, ConsumerJson.CreateSerializer()).EnsureAsync(new BrokerExecutionContextTests.Command(2),
                new RequestScheduleOptions(new RequestScheduleSpec("0 0 * * *"), RequestActor.CreateSystem("scheduler"))
                {
                    RouteValues = new RequestRouteValues(Resource: "actual")
                });
            return (wire.Route, wire.Body.ToArray());
        }

        var first = await EnsureAsync();

        // Act
        var second = await EnsureAsync();

        // Assert
        Assert.Equal("schedule://context/work/actual/execute", first.Route);
        Assert.Equal(first.Body, second.Body);
        Assert.DoesNotContain("trace", Encoding.UTF8.GetString(first.Body), StringComparison.OrdinalIgnoreCase);
        var expected = Uuid.CreateVersion5(Uuid.UrlNamespace, "portia:schedule:" + first.Route).ToString();
        using var document = JsonDocument.Parse(first.Body);
        var requestEnvelope = document.RootElement.GetProperty("request_envelope").GetBytesFromBase64();
        var envelope = ConsumerJson.CreateSerializer().DeserializeEnvelope(requestEnvelope);
        Assert.Equal(expected, envelope.Metadata.RequestId.ToString());
        Assert.Equal(envelope.Metadata.RequestId, envelope.Metadata.CorrelationId);
        Assert.Null(envelope.TraceContext);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ShouldUseConcreteRouteAndIndependentIdentitiesGivenNotificationDispatch(bool scheduled)
    {
        // Arrange
        var serializer = ConsumerJson.CreateSerializer();
        var parent =
            new RequestContext<BrokerExecutionContextTests.Command>(new BrokerExecutionContextTests.Command(1),
                RequestActor.System);
        var routeValues = new RequestRouteValues(Resource: "actual");
        var wire = new Wire();
        var ct = TestContext.Current.CancellationToken;
        var handler = new BrokerExecutionContextTests.Handler();
        await using var provider = BrokerExecutionContextTests.Services(handler).BuildServiceProvider();
        var scopes = new DependencyInjectionRequestDeliveryScopeFactory(provider.GetRequiredService<IServiceScopeFactory>());
        IRequestNotificationConsumer consumer;

        if (scheduled)
        {
            _ = await new FitzRequestScheduler(wire, serializer).ScheduleChildAsync(new BrokerExecutionContextTests.Command(2), parent,
                new RequestScheduleOptions(new RequestScheduleSpec("0 0 * * *"), RequestActor.CreateSystem("scheduler"))
                {
                    RouteValues = routeValues
                }, ct);
            consumer = new FitzScheduledRequestConsumer(wire, serializer, "schedule://context/work/*/execute",
                ConsumerJson.Catalog(), new AllowScheduledRequestActorValidator());
        }
        else
        {
            await new FitzNoticeRequestSender(wire, serializer).PublishChildAsync(new BrokerExecutionContextTests.Command(2),
                parent, new RequestNoticeOptions { RouteValues = routeValues, ActorToken = "credential" }, ct);
            consumer = new FitzNoticeRequestConsumer(wire, serializer, "notice://context/work/*",
                ConsumerJson.Catalog());
        }

        // Act
        await new RequestNotificationRunner(consumer, scopes).RunAsync(ct);

        // Assert
        Assert.Equal(2, handler.Contexts.Count);
        Assert.NotEqual(handler.Contexts[0].ExecutionId, handler.Contexts[1].ExecutionId);
        Assert.All(handler.Contexts, context =>
        {
            Assert.Equal(parent.CorrelationId, context.CorrelationId);
            Assert.Equal(scheduled ? handler.Contexts[0].CausationId : parent.CauseId, context.CausationId);
            Assert.Equal(scheduled
                    ? new ScheduleInvocation(wire.Route) { MessagingSystem = "fitz" }
                    : new NoticeInvocation(wire.Route) { MessagingSystem = "fitz" },
                context.Invocation);
        });

        if (scheduled)
        {
            var stored = Encoding.UTF8.GetString(wire.Body.Span);
            Assert.DoesNotContain("actor_token", stored, StringComparison.Ordinal);
            Assert.DoesNotContain("credential", stored, StringComparison.Ordinal);
            Assert.Contains("scheduler", stored, StringComparison.Ordinal);
            Assert.NotEqual(parent.CauseId, handler.Contexts[0].CausationId);
            Assert.NotEqual(handler.Contexts[0].RequestId, handler.Contexts[1].RequestId);
            Assert.All(handler.Contexts, context => Assert.True(RequestActor.IsSystem(context.Actor)));
        }
        else
        {
            var template = serializer.DeserializeEnvelope(wire.Body);
            Assert.All(handler.Contexts,
                context => Assert.Equal(template.Metadata.RequestId, context.RequestId));
        }
    }

    [Fact]
    public async Task ShouldRejectScheduleBeforePersistingGivenUserIdentity()
    {
        // Arrange
        var wire = new Wire();
        var scheduler = new FitzRequestScheduler(wire, ConsumerJson.CreateSerializer());
        var user = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim(ClaimTypes.NameIdentifier, "alice", ClaimValueTypes.String, "accounts")], "jwt"));
        var request = new BrokerExecutionContextTests.Command(2);
        var options = new RequestScheduleOptions(new RequestScheduleSpec("0 0 * * *"), user)
        {
            RouteValues = new RequestRouteValues(Resource: "actual")
        };

        // Act
        var error = await Record.ExceptionAsync(() =>
            scheduler.ScheduleAsync(request, options, TestContext.Current.CancellationToken).AsTask());

        // Assert
        _ = Assert.IsType<ArgumentException>(error);
        Assert.True(wire.Body.IsEmpty);
    }

    [Fact]
    public async Task ShouldUseAuthenticatedSystemAttributionGivenUnrelatedAnonymousClaims()
    {
        // Arrange
        var wire = new Wire();
        var scheduler = new FitzRequestScheduler(wire, ConsumerJson.CreateSerializer());
        var actor = new ClaimsPrincipal([
            new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "anonymous-fixture")]),
            .. RequestActor.CreateSystem("scheduler", "operations-fixture").Identities
        ]);
        var request = new BrokerExecutionContextTests.Command(2);
        var options = new RequestScheduleOptions(new RequestScheduleSpec("0 0 * * *"), actor)
        {
            RouteValues = new RequestRouteValues(Resource: "actual")
        };

        // Act
        _ = await scheduler.EnsureAsync(request, options, TestContext.Current.CancellationToken);

        // Assert
        using var stored = JsonDocument.Parse(wire.Body);
        Assert.Equal("scheduler", stored.RootElement.GetProperty("system_subject").GetString());
        Assert.Equal("operations-fixture", stored.RootElement.GetProperty("system_issuer").GetString());
    }

    [Fact]
    public async Task ShouldRejectScheduleGivenAmbiguousSystemAttribution()
    {
        // Arrange
        var wire = new Wire();
        var scheduler = new FitzRequestScheduler(wire, ConsumerJson.CreateSerializer());
        var actor = new ClaimsPrincipal([
            .. RequestActor.CreateSystem("first-system").Identities,
            .. RequestActor.CreateSystem("second-system").Identities
        ]);
        var request = new BrokerExecutionContextTests.Command(2);
        var options = new RequestScheduleOptions(new RequestScheduleSpec("0 0 * * *"), actor)
        {
            RouteValues = new RequestRouteValues(Resource: "actual")
        };

        // Act
        var error = await Record.ExceptionAsync(() =>
            scheduler.ScheduleAsync(request, options, TestContext.Current.CancellationToken).AsTask());

        // Assert
        _ = Assert.IsType<ArgumentException>(error);
        Assert.True(wire.Body.IsEmpty);
    }

    [Fact]
    public async Task ShouldPreserveStableWireNameGivenFiredSchedule()
    {
        // Arrange
        var serializer = ConsumerJson.CreateSerializer();
        var wire = new Wire();
        _ = await new FitzRequestScheduler(wire, serializer).ScheduleAsync(new BrokerExecutionContextTests.Command(2),
            new RequestScheduleOptions(new RequestScheduleSpec("0 0 * * *"), RequestActor.CreateSystem("scheduler"))
            {
                RouteValues = new RequestRouteValues(Resource: "actual")
            }, TestContext.Current.CancellationToken);
        var consumer = new FitzScheduledRequestConsumer(
            wire, serializer, "schedule://context/work/*/execute", ConsumerJson.Catalog(),
            new AllowScheduledRequestActorValidator());

        // Act
        await using var enumerator = consumer.ReadAsync(TestContext.Current.CancellationToken).GetAsyncEnumerator(TestContext.Current.CancellationToken);

        // Assert
        Assert.True(await enumerator.MoveNextAsync());
        Assert.Equal("consumer.context.command", enumerator.Current.Name);
    }

    [Theory]
    [InlineData(2, "scheduler", "portia")]
    [InlineData(1, "", "portia")]
    [InlineData(1, "   ", "portia")]
    [InlineData(1, "scheduler", "")]
    [InlineData(1, "scheduler", "   ")]
    public async Task ShouldRejectFiredScheduleGivenIncompleteSystemIdentity(int version, string subject, string issuer)
    {
        // Arrange
        var serializer = ConsumerJson.CreateSerializer();
        var wire = new Wire();
        var request = serializer.Serialize(new BrokerExecutionContextTests.Command(2), null,
            RequestMetadata.Create(), null);
        await wire.InjectScheduleAsync("schedule://context/work/actual/execute", JsonSerializer.SerializeToUtf8Bytes(
            new { version, system_subject = subject, system_issuer = issuer, request_envelope = request.ToArray() }));
        var consumer = new FitzScheduledRequestConsumer(wire, serializer, "schedule://context/work/*/execute",
            ConsumerJson.Catalog(), new AllowScheduledRequestActorValidator());

        // Act
        await using var enumerator = consumer.ReadAsync(TestContext.Current.CancellationToken).GetAsyncEnumerator(TestContext.Current.CancellationToken);


        // The entry is dropped rather than dispatched, and dropping it does not end the
        // subscription; the recorded runner fault carries why (see FitzNotificationFaultTests).
        // Assert
        Assert.False(await enumerator.MoveNextAsync());
    }

    [Fact]
    public async Task ShouldRejectScheduleGivenLegacyBearerToken()
    {
        // Arrange
        var serializer = ConsumerJson.CreateSerializer();
        var wire = new Wire();
        await wire.InjectScheduleAsync("schedule://context/work/actual/execute",
            serializer.Serialize(new BrokerExecutionContextTests.Command(2), "legacy-bearer-token",
                RequestMetadata.Create(), null));
        var consumer = new FitzScheduledRequestConsumer(wire, serializer, "schedule://context/work/*/execute",
            ConsumerJson.Catalog(), new AllowScheduledRequestActorValidator());

        // Act
        await using var enumerator = consumer.ReadAsync(TestContext.Current.CancellationToken).GetAsyncEnumerator(TestContext.Current.CancellationToken);


        // A legacy entry is never dispatched, and one of them no longer stops every other
        // schedule on the route; FitzNotificationFaultTests covers the reported diagnostic.
        // Assert
        Assert.False(await enumerator.MoveNextAsync());
    }

    [Theory]
    [InlineData(RequestScheduleDeliveryMode.One, ScheduleDeliveryMode.Once)]
    [InlineData(RequestScheduleDeliveryMode.Broadcast, ScheduleDeliveryMode.Broadcast)]
    public async Task ShouldCarryDeliveryModeUntranslatedGivenRequestedMode(
        RequestScheduleDeliveryMode requested,
        ScheduleDeliveryMode expected
    )
    {
        // Arrange
        var wire = new Wire();

        // Act
        var id = await new FitzRequestScheduler(wire, ConsumerJson.CreateSerializer()).ScheduleAsync(new BrokerExecutionContextTests.Command(2),
            new RequestScheduleOptions(new RequestScheduleSpec("0 0 * * *", requested), RequestActor.CreateSystem("scheduler"))
            {
                RouteValues = new RequestRouteValues(Resource: "actual")
            }, TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(expected, wire.Mode);
        Assert.Equal("schedule", id);
    }

    [Fact]
    public async Task ShouldRejectScheduleBeforePersistingGivenUndefinedDeliveryMode()
    {
        // Arrange
        var wire = new Wire();

        // Act
        var error = await Record.ExceptionAsync(() =>
            new FitzRequestScheduler(wire, ConsumerJson.CreateSerializer()).ScheduleAsync(new BrokerExecutionContextTests.Command(2),
                new RequestScheduleOptions(new RequestScheduleSpec("0 0 * * *", (RequestScheduleDeliveryMode)42), RequestActor.CreateSystem("scheduler"))
                {
                    RouteValues = new RequestRouteValues(Resource: "actual")
                }, TestContext.Current.CancellationToken).AsTask());

        // Assert
        _ = Assert.IsType<ArgumentOutOfRangeException>(error);
        Assert.True(wire.Body.IsEmpty);
    }

    [Fact]
    public async Task ShouldFailGivenBrokerReturningNoScheduleIdentity()
    {
        // Arrange
        var wire = new Wire { ReturnNoIdentity = true };

        // Act
        var error = await Record.ExceptionAsync(() =>
            new FitzRequestScheduler(wire, ConsumerJson.CreateSerializer()).ScheduleAsync(new BrokerExecutionContextTests.Command(2),
                new RequestScheduleOptions(new RequestScheduleSpec("0 0 * * *"), RequestActor.CreateSystem("scheduler"))
                {
                    RouteValues = new RequestRouteValues(Resource: "actual")
                }, TestContext.Current.CancellationToken).AsTask());

        // Assert
        var invalid = Assert.IsType<InvalidOperationException>(error);
        Assert.Contains("did not return an identity", invalid.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ShouldForwardBrokerIdentityGivenCreatedScheduleWhenCancelling()
    {
        // Arrange
        var wire = new Wire();
        var scheduler = new FitzRequestScheduler(wire, ConsumerJson.CreateSerializer());
        var id = await scheduler.ScheduleAsync(new BrokerExecutionContextTests.Command(2),
            new RequestScheduleOptions(new RequestScheduleSpec("0 0 * * *"), RequestActor.CreateSystem("scheduler"))
            {
                RouteValues = new RequestRouteValues(Resource: "actual")
            }, TestContext.Current.CancellationToken);

        // Act
        await scheduler.CancelAsync(id, TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(id, Assert.Single(wire.Cancellations));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task ShouldRejectCancellationBeforeBrokerGivenMissingScheduleIdentity(string? scheduleId)
    {
        // Arrange
        var wire = new Wire();

        // Act
        var error = await Record.ExceptionAsync(() =>
            new FitzRequestScheduler(wire, ConsumerJson.CreateSerializer()).CancelAsync(scheduleId!, TestContext.Current.CancellationToken).AsTask());

        // Assert
        _ = Assert.IsAssignableFrom<ArgumentException>(error);
        Assert.Empty(wire.Cancellations);
    }

    [Fact]
    public async Task ShouldRefuseNoticeGivenCatalogWithoutNoticeCapability()
    {
        // Arrange
        var registration = new RequestTransportRegistration(typeof(BrokerExecutionContextTests.Command),
            [RequestTransportId.Schedule], new RequestRouteAttribute("context", "work", "*", "execute"),
            new DiscriminatorAttribute("consumer.context.command"));
        var wire = new Wire();
        var sender = new FitzNoticeRequestSender(wire, new JsonRequestSerializer([registration], ConsumerJson.Options()));
        var request = new BrokerExecutionContextTests.Command(2);
        var options = new RequestNoticeOptions { RouteValues = new RequestRouteValues(Resource: "actual") };

        // Act
        var error = await Record.ExceptionAsync(() =>
            sender.PublishAsync(request, options, TestContext.Current.CancellationToken).AsTask());

        // Assert
        Assert.Contains("'notice'", Assert.IsType<InvalidOperationException>(error).Message, StringComparison.Ordinal);
        Assert.True(wire.Body.IsEmpty);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ShouldRefuseScheduleGivenCatalogWithoutScheduleCapability(bool ensure)
    {
        // Arrange
        var registration = new RequestTransportRegistration(typeof(BrokerExecutionContextTests.Command),
            [RequestTransportId.Notice], new RequestRouteAttribute("context", "work", "*", "execute"),
            new DiscriminatorAttribute("consumer.context.command"));
        var wire = new Wire();
        var scheduler = new FitzRequestScheduler(wire, new JsonRequestSerializer([registration], ConsumerJson.Options()));
        var request = new BrokerExecutionContextTests.Command(2);
        var options = new RequestScheduleOptions(new RequestScheduleSpec("0 0 * * *"), RequestActor.System)
        {
            RouteValues = new RequestRouteValues(Resource: "actual")
        };
        var ct = TestContext.Current.CancellationToken;

        // Act
        var error = await Record.ExceptionAsync(() =>
            ensure ? scheduler.EnsureAsync(request, options, ct).AsTask() : scheduler.ScheduleAsync(request, options, ct).AsTask());

        // Assert
        Assert.Contains("'schedule'", Assert.IsType<InvalidOperationException>(error).Message, StringComparison.Ordinal);
        Assert.True(wire.Body.IsEmpty);
    }

    sealed class Wire : INoticeClient, IScheduleClient
    {
        public ReadOnlyMemory<byte> Body { get; private set; }
        public string Route { get; private set; } = "";
        public ScheduleDeliveryMode? Mode { get; private set; }
        public List<string> Cancellations { get; } = [];
        public bool ReturnNoIdentity { get; init; }

        // Delivers a schedule notification through the shared subscription, as the broker would.
        public Task InjectScheduleAsync(string route, ReadOnlyMemory<byte> body) => PublishAsync(route, body);

        public Task UnsubscribeAllAsync(CancellationToken ct = default) => throw new NotSupportedException();

        public Task PublishAsync(string route, ReadOnlyMemory<byte> body, CancellationToken ct = default)
        {
            Route = route;
            Body = body;
            return Task.CompletedTask;
        }

        public Task PublishWithAckAsync(string route, ReadOnlyMemory<byte> body, CancellationToken ct = default) =>
            PublishAsync(route, body, ct);

        Task<NoticeSubscription> INoticeClient.SubscribeAsync(string selector, CancellationToken ct)
            => Task.FromResult(new NoticeSubscription(selector, Repeat(new NoticeMessage(Route, Body), ct),
                _ => ValueTask.CompletedTask, Task.CompletedTask));

        public async Task<string?> CreateAsync(
            string route,
            string cron,
            ScheduleDeliveryMode mode,
            ReadOnlyMemory<byte> payload,
            CancellationToken ct = default
        )
        {
            Mode = mode;
            await PublishAsync(route, payload, ct);
            return ReturnNoIdentity ? null : "schedule";
        }

        Task<ScheduleSubscription> IScheduleClient.SubscribeAsync(string selector, CancellationToken ct)
            => Task.FromResult(new ScheduleSubscription(selector, Repeat(new ScheduleNotification(Route, Body), ct),
                _ => ValueTask.CompletedTask, Task.CompletedTask));

        public Task CancelAsync(string id, CancellationToken ct = default)
        {
            Cancellations.Add(id);
            return Task.CompletedTask;
        }

        public Task CreateBatchAsync(IReadOnlyList<ScheduleEntry> entries, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<ScheduleListPage> ListAsync(string? continuation, ulong? limit, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<IReadOnlyList<ScheduleEntry>>
            ListBySelectorAsync(string selector, CancellationToken ct = default) => throw new NotSupportedException();

        static async IAsyncEnumerable<T> Repeat<T>(T value, [EnumeratorCancellation] CancellationToken ct)
        {
            await Task.Yield();
            ct.ThrowIfCancellationRequested();
            yield return value;
            yield return value;
        }
    }
}
