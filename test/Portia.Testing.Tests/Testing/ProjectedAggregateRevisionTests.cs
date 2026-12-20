// These fixtures deliberately bind a concrete projection store to exercise the store contract itself.
#pragma warning disable PORTIA112

namespace Cntryl.Portia;

/// <summary>Demonstrates returning the owning root's revision with a projected child row.</summary>
public sealed class ProjectedAggregateRevisionTests
{
    /// <summary>Changes to a sibling advance the root's revision even when the selected row stays unchanged.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ShouldRequireCurrentRootRevisionGivenSiblingChange(bool useCurrentRevision)
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var orderId = Uuid.CreateVersion4();
        var otherOrder = Uuid.CreateVersion4();
        var rows = new ProjectedOrderLines();
        await using var app = new ApplicationFixture(portia =>
        {
            _ = portia.Services.AddScoped(_ => rows);
            _ = portia.AddTestProjector<OrderLineRevisionProjector, ProjectedOrderLines>(new ProjectorIdentity("order-lines", OrderLineRevisionProjector.Source));
        });
        var executor = app.Services.GetRequiredService<IAggregateExecutor>();
        var context = new RequestDispatchContext(RequestActor.System);
        Assert.True((await Execute(orderId, order => order.SetLineLabel(1, "First"))).IsSuccess);
        await app.RunUntilIdleAsync([], ct);
        var (_, originalRevision) = rows.Read(orderId, 1);
        Assert.True((await Execute(orderId, order => order.SetLineLabel(2, "Second"))).IsSuccess);
        Assert.True((await Execute(orderId, order => order.RecordInspection())).IsSuccess);
        Assert.True((await Execute(otherOrder, order => order.SetLineLabel(1, "Unrelated"))).IsSuccess);
        await app.RunUntilIdleAsync([], ct);
        var (label, currentRevision) = rows.Read(orderId, 1);

        // Act
        var changed = await Execute(orderId, order =>
            order.RenameLine(1, useCurrentRevision ? currentRevision : originalRevision, "Updated"));

        // Assert
        Assert.Equal("First", label);
        Assert.Equal(1UL, originalRevision);
        Assert.Equal(2UL, currentRevision);
        Assert.Equal(("Unrelated", 1UL), rows.Read(otherOrder, 1));
        Assert.Equal(useCurrentRevision, changed.IsSuccess);
        var saved = await app.Services.Aggregates().HydrateAsync(new RevisionOrder(orderId), ct);
        Assert.NotNull(saved);
        Assert.Equal(useCurrentRevision ? "Updated" : "First", saved.Label(1));
        Assert.Equal(useCurrentRevision ? 3UL : 2UL, saved.Version);

        if (!useCurrentRevision)
            Assert.Equal(RequestErrorKind.Conflict, Assert.IsType<RequestError>(changed.Error).Kind);


        ValueTask<Result> Execute(Uuid id, Func<RevisionOrder, Result> decide) =>
            executor.ExecuteAsync(new RevisionOrder(id), order => AggregateOutcome.CommitOnSuccess(decide(order)),
                context, ct);
    }
}

sealed class RevisionOrder : Aggregate
{
    public const string Realm = "test";
    public const string Area = "revision-orders";

    readonly Dictionary<int, string> _lines = [];

    public RevisionOrder(Uuid id) : base(id, new EventStreamAddress(Realm, Area, id.ToString()))
    {
        On<OrderLineLabelSet>(fact => _lines[fact.Line] = fact.Label);
    }

    public string Label(int line) => _lines[line];

    public Result SetLineLabel(int line, string label)
    {
        RaiseEvent(new OrderLineLabelSet(line, label));
        return Result.Success;
    }

    public Result RecordInspection()
    {
        AuditEvent(new OrderLinesInspected());
        return Result.Success;
    }

    public Result RenameLine(int line, ulong expectedRevision, string label)
    {
        if (Version != expectedRevision)
            return RequestError.Conflict("The order changed. Read it again before renaming the line.");


        return SetLineLabel(line, label);
    }
}

[Discriminator("test.order_line_label_set", 1)]
sealed record OrderLineLabelSet(int Line, string Label) : DomainEvent;

[Discriminator("test.order_lines_inspected", 1)]
sealed record OrderLinesInspected : DomainEvent;

sealed class ProjectedOrderLines : InMemoryProjectionStore
{
    // This fixture records deterministic writes. A production store commits them with its checkpoint.
    readonly Dictionary<Uuid, ulong> _rootVersions = [];
    readonly Dictionary<(Uuid OrderId, int Line), string> _labels = [];

    public (string Label, ulong Revision) Read(Uuid orderId, int line) =>
        (_labels[(orderId, line)], _rootVersions[orderId]);

    public void Record(Uuid orderId, ulong revision, OrderLineLabelSet fact)
    {
        _rootVersions[orderId] = revision;
        _labels[(orderId, fact.Line)] = fact.Label;
    }
}

sealed class OrderLineRevisionProjector(ProjectedOrderLines rows) : IProjectorHandler<OrderLineLabelSet>
{
    public static EventStreamPattern Source { get; } =
        EventStreamPattern.ForPattern(RevisionOrder.Realm, RevisionOrder.Area);

    public ValueTask<Result> HandleAsync(IProjectorContext<OrderLineLabelSet> context, CancellationToken ct)
    {
        var fact = context.Trigger;
        rows.Record(fact.Metadata.AggregateId, fact.Metadata.AggregateVersion, fact);
        return ValueTask.FromResult(Result.Success);
    }
}
