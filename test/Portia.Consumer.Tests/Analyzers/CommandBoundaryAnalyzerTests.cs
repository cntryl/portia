using System.Collections.Immutable;
using System.Globalization;
using Microsoft.CodeAnalysis;

namespace Cntryl.Portia.Consumer;

public sealed class CommandBoundaryAnalyzerTests
{
    const string First = "await executor.ExecuteAsync(new Order(), order => AggregateOutcome.Commit(order.Change()), context, ct)";
    const string Second = "await executor.ExecuteAsync(new Stock(), stock => AggregateOutcome.Commit(stock.Change()), context, ct)";

    [Fact]
    public void ShouldReportBothCommitRequestsGivenSequentialWrites()
    {
        // Arrange
        const string body = $"{First}; return {Second};";

        // Act
        var diagnostics = Analyze(body);

        // Assert
        var diagnostic = Assert.Single(diagnostics, item => item.Id == "PORTIA218");
        Assert.Contains("HandleAsync", Source(diagnostic.Location));
        Assert.Equal([First[6..], Second[6..]], diagnostic.AdditionalLocations.Select(Source));
        Assert.Contains("Order", diagnostic.GetMessage(CultureInfo.InvariantCulture));
        Assert.Contains("Stock", diagnostic.GetMessage(CultureInfo.InvariantCulture));
    }

    [Fact]
    public void ShouldReportCommitsInsideForwardingHelpersGivenSequentialAwait()
    {
        // Arrange
        const string helper = $$"""
            async ValueTask<Result> Place(IRequestContext<Place> context, CancellationToken ct)
            {
                {{First}}.ConfigureAwait(false);
                return {{Second}}.ConfigureAwait(false);
            }
            """;

        // Act
        var diagnostics = Analyze("return await Place(context, ct);", helper);

        // Assert
        var diagnostic = Assert.Single(diagnostics, item => item.Id == "PORTIA218");
        Assert.Equal([First[6..], Second[6..]], diagnostic.AdditionalLocations.Select(Source));
    }

    [Fact]
    public void ShouldReportCommitsGivenAForwardedPairOnOneReturnBranch()
    {
        // Arrange
        const string helper = $"async ValueTask<Result> WriteBoth(IRequestContext<Place> context, CancellationToken ct) {{ {First}; return {Second}; }}";
        const string body = $"if (context.Request.First) return await WriteBoth(context, ct); return {First};";

        // Act
        var diagnostics = Analyze(body, helper);

        // Assert
        var diagnostic = Assert.Single(diagnostics, item => item.Id == "PORTIA218");
        Assert.Equal([First[6..], Second[6..]], diagnostic.AdditionalLocations.Select(Source));
    }

    [Theory]
    [InlineData($"if (context.Request.First) return {First}; return {Second};")]
    [InlineData($"if (context.Request.First) {{ {First}; }} if (!context.Request.First) return {Second}; return Result.Success;")]
    [InlineData($"return {First};\n#pragma warning disable CS0162\nreturn {Second};")]
    [InlineData($"{First}; return {First};")]
    [InlineData($"{First}; return await executor.ExecuteAsync(new Stock(), stock => AggregateOutcome.Discard(stock.Change()), context, ct);")]
    [InlineData($"{First}; return await executor.ExecuteAsync(new Stock(), stock => AggregateOutcome.CommitOnSuccess(stock.Change()), context, ct);")]
    [InlineData($"try {{ {First}; }} catch (EventStreamConcurrencyException) {{ return {Second}; }} return Result.Success;")]
    [InlineData($"while (context.Request.First) {{ {First}; return {Second}; }} return Result.Success;")]
    [InlineData($"if (context.Request.First) return Result.Success; {First}; return await executor.ExecuteAsync(new Stock(), _ => AggregateOutcome.Commit(Result.Success), context, ct);")]
    [InlineData($"{First}; return await executor.ExecuteAsync(new Stock(), stock => {{ System.Func<Result> later = () => stock.Change(); return AggregateOutcome.Commit(Result.Success); }}, context, ct);")]
    [InlineData($"{First}; return await executor.ExecuteAsync(new Stock(), stock => AggregateOutcome.Commit(false ? stock.Change() : Result.Success), context, ct);")]
    public void ShouldKeepQuietGivenAnUnprovenPair(string body)
    {
        // Arrange
        var source = body;

        // Act
        var diagnostics = Analyze(source);

        // Assert
        Assert.DoesNotContain(diagnostics, item => item.Id == "PORTIA218");
    }

    [Fact]
    public void ShouldReportTheForeignCommitRequestGivenAnOwnerAndAnExplicitConditionalCommit()
    {
        // Arrange
        const string call = "executor.ExecuteAsync(new ForeignStock(), stock => AggregateOutcome.CommitOnSuccess(stock.Change()), context, ct)";

        // Act
        var diagnostics = Analyze($"return await {call};");

        // Assert
        var diagnostic = Assert.Single(diagnostics, item => item.Id == "PORTIA219");
        Assert.Equal(call, Source(diagnostic.Location));
        Assert.Contains("Orders", diagnostic.GetMessage(CultureInfo.InvariantCulture));
        Assert.Contains("Inventory", diagnostic.GetMessage(CultureInfo.InvariantCulture));
    }

    [Fact]
    public void ShouldKeepQuietGivenForeignReadsAndDiscard()
    {
        // Arrange
        const string body = """
            await reader.HydrateAsync(new ForeignStock(), ct);
            return await executor.ExecuteAsync(new ForeignStock(), stock => AggregateOutcome.Discard(stock.Change()), context, ct);
            """;

        // Act
        var diagnostics = Analyze(body);

        // Assert
        Assert.DoesNotContain(diagnostics, item => item.Id == "PORTIA219");
    }

    [Fact]
    public void ShouldKeepQuietGivenForeignPreflightAndAnOwningCommit()
    {
        // Arrange
        const string body = $"await reader.HydrateAsync(new ForeignStock(), ct); return {First};";

        // Act
        var diagnostics = Analyze(body);

        // Assert
        Assert.Empty(diagnostics.Where(item => item.Id is "PORTIA218" or "PORTIA219" or "PORTIA220"));
    }

    [Fact]
    public void ShouldKeepQuietGivenScheduledDispatchToOwningCommands()
    {
        // Arrange
        const string body = """
            foreach (var operation in context.Request.Due ?? [])
            {
                var outcome = await requests.SendAsync(new ReconcileChild(operation), context, ct);
                if (!outcome.IsSuccess)
                    return outcome;
            }
            return Result.Success;
            """;

        // Act
        var diagnostics = Analyze(body, scheduled: true);

        // Assert
        Assert.Empty(diagnostics.Where(item => item.Id is "PORTIA218" or "PORTIA219" or "PORTIA220"));
    }

    [Fact]
    public void ShouldKeepQuietGivenScheduledPublicationToOwningQueues()
    {
        // Arrange
        const string body = """
            _ = await reader.HydrateAsync(new ForeignStock(), ct);
            foreach (var operation in context.Request.Due ?? [])
                await queue.EnqueueAsync(new ReconcileChild(operation), RequestRouteValues.None, queueCredential, context, ct);
            return Result.Success;
            """;

        // Act
        var diagnostics = Analyze(body, scheduled: true);

        // Assert
        Assert.Empty(diagnostics.Where(item => item.Id is "PORTIA218" or "PORTIA219" or "PORTIA220"));
    }

    [Fact]
    public void ShouldReportTheForeignCommitGivenAScheduledCommand()
    {
        // Arrange
        const string body = "return await executor.ExecuteAsync(new ForeignStock(), stock => AggregateOutcome.Commit(stock.Change()), context, ct);";

        // Act
        var diagnostics = Analyze(body, scheduled: true);

        // Assert
        _ = Assert.Single(diagnostics, item => item.Id == "PORTIA219");
    }

    [Fact]
    public void ShouldKeepQuietGivenExplicitFailureInAConditionalCommit()
    {
        // Arrange
        const string body = """
            return await executor.ExecuteAsync(new ForeignStock(), stock =>
            {
                stock.Change();
                return AggregateOutcome.CommitOnSuccess(RequestError.Conflict("Rejected"));
            }, context, ct);
            """;

        // Act
        var diagnostics = Analyze(body);

        // Assert
        Assert.DoesNotContain(diagnostics, item => item.Id == "PORTIA219");
    }

    [Fact]
    public void ShouldReportBothCommitsGivenAVisibleSuccessAndASave()
    {
        // Arrange
        const string body = """
            await executor.ExecuteAsync(new Order(), order =>
            {
                order.Change();
                return AggregateOutcome.CommitOnSuccess(Result<bool>.Success(true));
            }, context, ct);
            await aggregateWriter.SaveAsync(new Stock(), context, ct);
            return Result.Success;
            """;

        // Act
        var diagnostics = Analyze(body);

        // Assert
        var diagnostic = Assert.Single(diagnostics, item => item.Id == "PORTIA218");
        Assert.Equal("aggregateWriter.SaveAsync(new Stock(), context, ct)", Source(diagnostic.AdditionalLocations[1]));
    }

    [Fact]
    public void ShouldReportTheForeignCommitGivenAggregateMetadataFromAnotherCoreLayer()
    {
        // Arrange
        var layer = ApplicationAnalyzerCompilation.Create("Shop.Core.Billing",
            [("Features/Billing/Aggregates/Invoice.cs", AggregateSource("Billing", "Invoice"))], "/workspace/Shop.Core.Billing");
        const string call = "executor.ExecuteAsync(new Shop.Core.Features.Billing.Aggregates.Invoice(), invoice => AggregateOutcome.Commit(invoice.Change()), context, ct)";

        // Act
        var diagnostics = Analyze($"return await {call};", references: [layer.ToMetadataReference()]);

        // Assert
        var diagnostic = Assert.Single(diagnostics, item => item.Id == "PORTIA219");
        Assert.Equal(call, Source(diagnostic.Location));
        Assert.Contains("Billing", diagnostic.GetMessage(CultureInfo.InvariantCulture));
    }

    [Fact]
    public void ShouldReportUnaryReplayAndRawAppendGivenExactPortiaCalls()
    {
        // Arrange
        const string helpers = """
            void Replay(CancellationToken ct) => _ = events.ReadAsync(default(EventStreamAddress), 0, ct);
            void Append(CancellationToken ct) => _ = writer.AppendAsync(default, 0, [], ct);
            """;

        // Act
        var diagnostics = Analyze("Replay(ct); Append(ct); return await ValueTask.FromResult(Result.Success);", helpers);

        // Assert
        Assert.Equal(["events.ReadAsync(default(EventStreamAddress), 0, ct)", "writer.AppendAsync(default, 0, [], ct)"],
            diagnostics.Where(item => item.Id == "PORTIA220").Select(item => Source(item.Location)).Order());
    }

    [Fact]
    public void ShouldKeepQuietGivenExactRecordAndUncalledReplay()
    {
        // Arrange
        const string helper = "void Replay(CancellationToken ct) => _ = events.ReadAsync(default(EventStreamAddress), 0, ct);";

        // Act
        var diagnostics = Analyze("await events.ReadRecordAsync(default, 0, ct); return Result.Success;", helper);

        // Assert
        Assert.DoesNotContain(diagnostics, item => item.Id == "PORTIA220");
    }

    [Fact]
    public void ShouldKeepQuietGivenAStreamingHandlerAndAnUnrelatedReadMethod()
    {
        // Arrange
        var files = new (string Path, string Source)[]
        {
            ("Features/Orders/Queries/Watch.cs", """
                using Cntryl.Portia;
                namespace Shop.Core.Features.Orders.Queries;
                public sealed record Watch : IStreamRequest<int>;
                """),
            ("Features/Orders/Handlers/WatchHandler.cs", """
                using Cntryl.Portia;
                using System.Collections.Generic;
                using System.Runtime.CompilerServices;
                using System.Threading;
                using Shop.Core.Features.Orders.Queries;
                namespace Shop.Core.Features.Orders.Handlers;
                public sealed class WatchHandler(IDomainEventReader events) : IStreamRequestHandler<Watch, int>
                {
                    public async IAsyncEnumerable<int> HandleAsync(IRequestContext<Watch> context, [EnumeratorCancellation] CancellationToken ct)
                    {
                        await foreach (var record in events.ReadAsync(default(EventStreamAddress), 0, ct))
                            yield return 1;
                    }
                }
                """)
        };

        // Act
        var diagnostics = Analyze("_ = ReadAsync(); return Result.Success;", "static int ReadAsync() => 1;", extraFiles: files);

        // Assert
        Assert.DoesNotContain(diagnostics, item => item.Id == "PORTIA220");
    }

    [Fact]
    public void ShouldReportReplayGivenAnInvokedLocalFunction()
    {
        // Arrange
        const string call = "events.ReadAsync(default(EventStreamAddress), 0, ct)";
        const string body = $"void Replay() => _ = {call}; Replay(); return Result.Success;";

        // Act
        var diagnostics = Analyze(body);

        // Assert
        var diagnostic = Assert.Single(diagnostics, item => item.Id == "PORTIA220");
        Assert.Equal(call, Source(diagnostic.Location));
    }

    [Fact]
    public void ShouldRespectSourceSuppressionGivenAnotherUnsuppressedRawCall()
    {
        // Arrange
        const string body = """
            #pragma warning disable PORTIA220
            _ = writer.AppendAsync(default, 0, [], ct);
            #pragma warning restore PORTIA220
            _ = writer.AppendAsync(default, 1, [], ct);
            return Result.Success;
            """;

        // Act
        var diagnostics = Analyze(body);

        // Assert
        var diagnostic = Assert.Single(diagnostics, item => item.Id == "PORTIA220");
        Assert.Equal("writer.AppendAsync(default, 1, [], ct)", Source(diagnostic.Location));
    }

    [Fact]
    public void ShouldReportOnlyTheRealHandlerGivenAnUnusedMethodWithTheSameSignature()
    {
        // Arrange
        const string helpers = $$"""
            async ValueTask<Result> WriteOther(IRequestContext<Place> context, CancellationToken ct)
            {
                {{First}};
                return {{Second}};
            }
            """;

        // Act
        var diagnostics = Analyze($"return {First};", helpers);

        // Assert
        Assert.DoesNotContain(diagnostics, item => item.Id == "PORTIA218");
    }

    [Theory]
    [InlineData(false, true, false, "Core")]
    [InlineData(true, false, false, "Core")]
    [InlineData(true, true, true, "Core")]
    [InlineData(true, true, false, "Adapter")]
    public void ShouldKeepNewRulesQuietGivenAnIneligibleProject(bool commandBoundaries, bool layout, bool isTest, string role)
    {
        // Arrange
        const string body = $"writer.AppendAsync(default, 0, [], ct); {First}; return {Second};";

        // Act
        var diagnostics = Analyze(body, commandBoundaries: commandBoundaries, layout: layout, isTest: isTest, role: role);

        // Assert
        Assert.DoesNotContain(diagnostics, item => item.Id is "PORTIA218" or "PORTIA219" or "PORTIA220");
    }

    static string Source(Location location) => location.SourceTree!.GetText().ToString(location.SourceSpan);

    static ImmutableArray<Diagnostic> Analyze(
        string body,
        string helpers = "",
        bool commandBoundaries = true,
        bool layout = true,
        bool isTest = false,
        string role = "Core",
        MetadataReference[]? references = null,
        (string Path, string Source)[]? extraFiles = null,
        bool scheduled = false
    ) => ApplicationAnalyzerCompilation.Analyze("Shop.Core", new ApplicationBoundaryAnalyzer(),
        [
            ("Features/Orders/Commands/Place.cs", $$"""
                using Cntryl.Portia;
                namespace Shop.Core.Features.Orders.Commands;
                public sealed record Place(bool First, Uuid[]? Due = null) : IRequest{{(scheduled ? ", ISchedulable, IQueuable" : "")}};
                public sealed record ReconcileChild(Uuid RequestId) : IRequest, IIdentifiedRequest, IQueuable;
                """),
            ("Features/Orders/Aggregates/Order.cs", AggregateSource("Orders", "Order")),
            ("Features/Orders/Aggregates/Stock.cs", AggregateSource("Orders", "Stock")),
            ("Features/Inventory/Aggregates/ForeignStock.cs", AggregateSource("Inventory", "ForeignStock")),
            ("Features/Orders/Handlers/PlaceHandler.cs", $$"""
                using Cntryl.Portia;
                using System.Threading;
                using System.Threading.Tasks;
                using Shop.Core.Features.Orders.Commands;
                using Shop.Core.Features.Orders.Aggregates;
                using Shop.Core.Features.Inventory.Aggregates;
                namespace Shop.Core.Features.Orders.Handlers;
                public sealed class PlaceHandler(IAggregateExecutor executor, IAggregateReader reader,
                    IDomainEventReader events, IDomainEventWriter writer, IAggregateWriter aggregateWriter,
                    IRequestBus requests, IRequestQueuePublisher queue, string? queueCredential) : IRequestHandler<Place>
                {
                    public async ValueTask<Result> HandleAsync(IRequestContext<Place> context, CancellationToken ct)
                    {
                        {{body}}
                    }
                    {{helpers}}
                }
                """),
            .. extraFiles ?? []
        ], enabled: layout, isTest: isTest, projectRole: role, references: references, commandBoundaries: commandBoundaries);

    static string AggregateSource(string feature, string aggregate) => $$"""
        using Cntryl.Portia;
        namespace Shop.Core.Features.{{feature}}.Aggregates;
        public sealed class {{aggregate}}() : Aggregate(Uuid.Empty, new EventStreamAddress("r", "a", "{{aggregate}}"))
        {
            public Result Change() => Result.Success;
        }
        """;
}
