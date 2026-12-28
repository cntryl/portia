using System.Collections.Immutable;
using System.Globalization;
using Microsoft.CodeAnalysis;

namespace Cntryl.Portia.Consumer;

public sealed class CommandBoundaryAnalyzerTests
{
    const string First = "await executor.ExecuteAsync(new Order(), order => AggregateOutcome.Commit(order.Change()), context, ct)";
    const string FirstOnOrder = "await executor.ExecuteAsync(order, value => AggregateOutcome.Commit(value.Change()), context, ct)";
    const string Second = "await executor.ExecuteAsync(new Stock(), stock => AggregateOutcome.Commit(stock.Change()), context, ct)";
    const string ConditionalOrder = "await executor.ExecuteAsync(new Order(), order => AggregateOutcome.CommitOnSuccess(order.Change()), context, ct)";
    const string ConditionalStock = "await executor.ExecuteAsync(new Stock(), stock => AggregateOutcome.CommitOnSuccess(stock.Change()), context, ct)";
    const string Send = "requests.SendAsync(new ReconcileChild(Uuid.Empty), context, ct)";

    [Theory]
    [InlineData($"{First}; return await {Send};", Send)]
    [InlineData($"return await {Send};", Send)]
    [InlineData("return await RequestBusExtensions.SendAsync(requests, new ReconcileChild(Uuid.Empty), context.Actor, ct);",
        "RequestBusExtensions.SendAsync(requests, new ReconcileChild(Uuid.Empty), context.Actor, ct)")]
    [InlineData("return await requests.DispatchAsync(new ReconcileChild(Uuid.Empty), requests.CreateContext(context.Actor), ct);",
        "requests.DispatchAsync(new ReconcileChild(Uuid.Empty), requests.CreateContext(context.Actor), ct)")]
    [InlineData("var outcome = await requests.SendAsync<int>(new ReconcileTotal(), context, ct); return outcome.IsSuccess ? Result.Success : Result.Failure(outcome.Error);",
        "requests.SendAsync<int>(new ReconcileTotal(), context, ct)")]
    public void ShouldReportDispatchGivenACommandHandler(string body, string site)
    {
        // Arrange
        var source = body;

        // Act
        var diagnostics = Analyze(source);

        // Assert
        var diagnostic = Assert.Single(diagnostics, item => item.Id == "PORTIA221");
        Assert.Equal(site, Source(diagnostic.Location));
        Assert.Contains("reactor", diagnostic.GetMessage(CultureInfo.InvariantCulture));
    }

    [Fact]
    public void ShouldReportDispatchGivenAStaticallyResolvedSourceHelper()
    {
        // Arrange
        const string site = "bus.SendAsync(new ReconcileChild(Uuid.Empty), parent, token)";
        (string Path, string Source)[] files =
        [
            ("Features/Inventory/Execution/FollowUp.cs", $$"""
                using Cntryl.Portia;
                using System.Threading;
                using System.Threading.Tasks;
                using Shop.Core.Features.Orders.Commands;
                namespace Shop.Core.Features.Inventory.Execution;
                internal static class FollowUp
                {
                    internal static ValueTask<Result> Send(this IRequestBus bus, IExecutionContext parent, CancellationToken token) => {{site}};
                }
                """)
        ];
        const string body = "return await Shop.Core.Features.Inventory.Execution.FollowUp.Send(requests, context, ct);";

        // Act
        var diagnostics = Analyze(body, extraFiles: files);

        // Assert
        var diagnostic = Assert.Single(diagnostics, item => item.Id == "PORTIA221");
        Assert.Equal(site, Source(diagnostic.Location));
    }

    [Theory]
    [InlineData($"ValueTask<Result> Forward() => {Send}; return await Forward();", true)]
    [InlineData($"ValueTask<Result> Forward() => {Send}; return {First};", false)]
    [InlineData($"if (false) return await {Send}; return {First};", false)]
    [InlineData($"System.Func<ValueTask<Result>> defer = () => {Send}; return {First};", false)]
    [InlineData("IUnaryRequest request = new ReconcileChild(Uuid.Empty); return await requests.SendAsync(request, context, ct);", false)]
    [InlineData("return await requests.SendAsync(new ReadStock(), context, ct);", false)]
    [InlineData("return await requests.SendAsync(context.Request, context, ct);", false)]
    public void ShouldDistinguishDispatchGivenDifferentCallPathsAndRequestTypes(string body, bool reports)
    {
        // Arrange
        var source = body;
        var readOnly = body.Contains("context.Request,", StringComparison.Ordinal);

        // Act
        var diagnostics = Analyze(source, readOnly: readOnly);

        // Assert
        Assert.Equal(reports, diagnostics.Any(item => item.Id == "PORTIA221"));
    }

    [Fact]
    public void ShouldAllowDispatchGivenAReactor()
    {
        // Arrange
        (string Path, string Source)[] files =
        [
            ("Features/Orders/Reactors/OrderPlacedReactor.cs", """
                using Cntryl.Portia;
                using System.Threading;
                using System.Threading.Tasks;
                using Shop.Core.Features.Orders.Commands;
                namespace Shop.Core.Features.Orders.Reactors;
                public sealed record OrderPlaced : DomainEvent;
                public sealed class OrderPlacedReactor(IRequestBus requests) : IReactorHandler<OrderPlaced>
                {
                    public ValueTask<Result> HandleAsync(IReactorContext<OrderPlaced> context, CancellationToken ct) =>
                        requests.SendAsync(new ReconcileChild(Uuid.Empty), context, ct);
                }
                """)
        ];

        // Act
        var diagnostics = Analyze($"return {First};", extraFiles: files);

        // Assert
        Assert.DoesNotContain(diagnostics, item => item.Id == "PORTIA221");
    }

    [Theory]
    [InlineData($"await {Send}; return Result.Success;", Send)]
    [InlineData($"_ = await {Send}; return Result.Success;", Send)]
    [InlineData($"_ = {First}.ConfigureAwait(false); return Result.Success;", First)]
    [InlineData($"var outcome = {First}; return Result.Success;", First)]
    [InlineData($"Result outcome; outcome = {First}; return Result.Success;", First)]
    [InlineData("await requests.SendAsync<int>(new ReconcileTotal(), context, ct); return Result.Success;",
        "requests.SendAsync<int>(new ReconcileTotal(), context, ct)")]
    public void ShouldReportAnUnusedResultGivenAnAwaitedPortiaCall(string body, string site)
    {
        // Arrange
        var expected = site.StartsWith("await ", StringComparison.Ordinal) ? site[6..] : site;

        // Act
        var diagnostics = Analyze(body);

        // Assert
        var diagnostic = Assert.Single(diagnostics, item => item.Id == "PORTIA222");
        Assert.Equal(expected, Source(diagnostic.Location));
    }

    [Theory]
    [InlineData($"return {First};")]
    [InlineData($"var outcome = {First}; return outcome.IsSuccess ? Result.Success : outcome;")]
    [InlineData($"return Keep({First});", "static Result Keep(Result result) => result;")]
    [InlineData($"Result _; _ = {First}; return _;")]
    [InlineData("await aggregateWriter.SaveAsync(new Order(), context, ct); return Result.Success;")]
    [InlineData("await requests.SendAsync(new ReadStock(), context, ct); return Result.Success;")]
    [InlineData("await ExecuteAsync(); return Result.Success;", "static ValueTask<Result> ExecuteAsync() => ValueTask.FromResult(Result.Success);")]
    public void ShouldKeepQuietGivenAUsedResultOrAnUnrelatedCall(string body, string helpers = "")
    {
        // Arrange
        var source = body;

        // Act
        var diagnostics = Analyze(source, helpers);

        // Assert
        Assert.DoesNotContain(diagnostics, item => item.Id == "PORTIA222");
    }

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

    [Theory]
    [InlineData(ConditionalOrder, ConditionalStock, "if (!placed.IsSuccess) return placed;")]
    [InlineData(ConditionalOrder, ConditionalStock, "")]
    [InlineData(ConditionalOrder, Second, "")]
    [InlineData(First, ConditionalStock, "")]
    [InlineData(First, ConditionalStock, "if (!placed.IsSuccess) return placed;")]
    [InlineData(First, ConditionalStock, "if (placed.IsSuccess) return placed;")]
    [InlineData(ConditionalOrder, Second, "if (!placed.IsSuccess) return placed;")]
    [InlineData(ConditionalOrder, Second, "placed = Result.Failure(RequestError.Conflict(\"Other\")); if (placed.IsSuccess) return placed;")]
    [InlineData(ConditionalOrder, ConditionalOrder, "if (!placed.IsSuccess) return placed;")]
    public void ShouldWarnAtBothSitesGivenAPossibleSecondSave(string first, string second, string guard)
    {
        // Arrange
        var body = $"var placed = {first}.ConfigureAwait(false); {guard} var reserved = {second}; return placed.IsSuccess ? reserved : placed;";

        // Act
        var diagnostics = Analyze(body);

        // Assert
        var diagnostic = Assert.Single(diagnostics);
        Assert.Equal("PORTIA224", diagnostic.Id);
        Assert.Equal(DiagnosticSeverity.Warning, diagnostic.Severity);
        Assert.Equal("HandleAsync", Source(diagnostic.Location));
        Assert.Equal([first[6..], second[6..]], diagnostic.AdditionalLocations.Select(Source));
    }

    [Theory]
    [InlineData(ConditionalOrder, ConditionalStock)]
    [InlineData(ConditionalOrder, Second)]
    [InlineData(First, ConditionalStock)]
    public void ShouldPreserveBothSitesGivenADirectSuccessGuard(string first, string second)
    {
        // Arrange
        var body = $"var a = {first}; if (!a.IsSuccess) return a; return {second}.ConfigureAwait(false);";

        // Act
        var diagnostics = Analyze(body);

        // Assert
        var diagnostic = Assert.Single(diagnostics);
        Assert.Equal("PORTIA224", diagnostic.Id);
        Assert.Equal([first[6..], second[6..]], diagnostic.AdditionalLocations.Select(Source));
    }

    [Fact]
    public void ShouldStillReportAnUnusedResultGivenADifferentGuardedResult()
    {
        // Arrange
        const string body = $"var a = {ConditionalOrder}; var b = {ConditionalStock}; if (!b.IsSuccess) return b; return Result.Success;";

        // Act
        var diagnostics = Analyze(body);

        // Assert
        var unused = Assert.Single(diagnostics, item => item.Id == "PORTIA222");
        Assert.Equal(ConditionalOrder[6..], Source(unused.Location));
        _ = Assert.Single(diagnostics, item => item.Id == "PORTIA224");
    }

    [Fact]
    public void ShouldReportBothWarningsGivenAnIgnoredResultBeforeAConditionalSave()
    {
        // Arrange
        const string body = $"{First}; return {ConditionalStock};";

        // Act
        var diagnostics = Analyze(body);

        // Assert
        Assert.Equal(["PORTIA222", "PORTIA224"], diagnostics.Select(item => item.Id).Order(StringComparer.Ordinal));
    }

    [Theory]
    [InlineData("while (context.Request.First)")]
    [InlineData("foreach (var id in context.Request.Due ?? [])")]
    [InlineData("for (;;)")]
    public void ShouldWarnAtTheConditionalSaveGivenALoopThatContinuesOnSuccess(string loop)
    {
        // Arrange
        var body = $"{loop} {{ var result = {ConditionalOrder}; if (!result.IsSuccess) return result; }} return Result.Success;";

        // Act
        var diagnostics = Analyze(body);

        // Assert
        var diagnostic = Assert.Single(diagnostics);
        Assert.Equal("PORTIA225", diagnostic.Id);
        Assert.Equal(DiagnosticSeverity.Warning, diagnostic.Severity);
        Assert.Equal(ConditionalOrder[6..], Source(diagnostic.Location));
    }

    [Theory]
    [InlineData($"if (context.Request.First) return {ConditionalOrder}; return {ConditionalStock};")]
    [InlineData($"return context.Request.First switch {{ true => {ConditionalOrder}, false => {Second} }};")]
    [InlineData($"var placed = {ConditionalOrder}.ConfigureAwait(false); if (placed.IsSuccess) return placed; return {ConditionalStock};")]
    [InlineData($"Result placed; placed = {ConditionalOrder}; if (!placed.IsSuccess) return {Second}; return placed;")]
    [InlineData($"if (({ConditionalOrder}).IsSuccess) return Result.Success; return {Second};")]
    [InlineData($"while (context.Request.First) {{ var result = {ConditionalOrder}; if (result.IsSuccess) break; }} return Result.Success;")]
    [InlineData($"Result result; do {{ result = {ConditionalOrder}; }} while (!result.IsSuccess); return result;")]
    [InlineData($"foreach (var id in context.Request.Due ?? []) {{ return {ConditionalOrder}; }} return Result.Success;")]
    [InlineData($"do {{ var result = {ConditionalOrder}; if (!result.IsSuccess) return result; }} while (false); return Result.Success;")]
    [InlineData($"var a = {ConditionalOrder}; if (!a.IsSuccess) return a; return await executor.ExecuteAsync(new Stock(), s => AggregateOutcome.Discard(s.Change()), context, ct);")]
    [InlineData($"var a = {ConditionalOrder}; if (!a.IsSuccess) return a; return await executor.ExecuteAsync(new Stock(), s => {{ s.Change(); return AggregateOutcome.CommitOnSuccess(Result.Failure(RequestError.Conflict(\"No\"))); }}, context, ct);")]
    public void ShouldKeepQuietGivenAtMostOneSuccessfulConditionalSave(string body)
    {
        // Arrange
        var source = body;

        // Act
        var diagnostics = Analyze(source);

        // Assert
        Assert.Empty(diagnostics);
    }

    [Fact]
    public void ShouldKeepThePairWarningGivenASuppressedLoopWarning()
    {
        // Arrange
        const string body = $$"""
            var first = {{ConditionalOrder}};
            if (!first.IsSuccess) return first;
            foreach (var id in context.Request.Due ?? [])
            {
                #pragma warning disable PORTIA225
                var next = {{ConditionalStock}};
                #pragma warning restore PORTIA225
                if (!next.IsSuccess) return next;
            }
            return Result.Success;
            """;

        // Act
        var diagnostics = Analyze(body);

        // Assert
        var diagnostic = Assert.Single(diagnostics);
        Assert.Equal("PORTIA224", diagnostic.Id);
        Assert.Equal([ConditionalOrder[6..], ConditionalStock[6..]], diagnostic.AdditionalLocations.Select(Source));
    }

    [Fact]
    public void ShouldKeepBothCertainSitesGivenAnEarlierConditionalSave()
    {
        // Arrange
        const string body = $"var a = {ConditionalOrder}; if (!a.IsSuccess) return a; var b = {First}; if (!b.IsSuccess) return b; return {Second};";

        // Act
        var diagnostics = Analyze(body);

        // Assert
        var diagnostic = Assert.Single(diagnostics);
        Assert.Equal("PORTIA218", diagnostic.Id);
        Assert.Equal([First[6..], Second[6..]], diagnostic.AdditionalLocations.Select(Source));
    }

    [Fact]
    public void ShouldWarnAtTheTwoCallsGivenOneConditionalSaveHelper()
    {
        // Arrange
        const string helper = "ValueTask<Result> Save(Order order, IExecutionContext parent, CancellationToken token) => executor.ExecuteAsync(order, o => AggregateOutcome.CommitOnSuccess(o.Change()), parent, token);";
        const string body = "var a = await Save(new Order(), context, ct); if (!a.IsSuccess) return a; return await Save(new Order(), context, default);";

        // Act
        var diagnostics = Analyze(body, helper);

        // Assert
        var diagnostic = Assert.Single(diagnostics);
        Assert.Equal("PORTIA224", diagnostic.Id);
        Assert.Equal(["Save(new Order(), context, ct)", "Save(new Order(), context, default)"], diagnostic.AdditionalLocations.Select(Source));
    }

    [Theory]
    [InlineData("return await", "", false)]
    [InlineData("var result = await", "return RequestError.Conflict(result.IsSuccess.ToString());", true)]
    public void ShouldDistinguishRefusalGivenAHelperThatCanChangeTheResult(string prefix, string suffix, bool warns)
    {
        // Arrange
        var helper = $$"""
            async ValueTask<Result> Place(IRequestContext<Place> context, CancellationToken ct)
            {
                {{prefix}} executor.ExecuteAsync(new Order(), o => AggregateOutcome.CommitOnSuccess(o.Change()), context, ct).ConfigureAwait(false);
                {{suffix}}
            }
            """;
        const string body = $"var a = await Place(context, ct); if (a.IsSuccess) return a; return {Second};";

        // Act
        var diagnostics = Analyze(body, helper);

        // Assert
        Assert.Equal(warns, diagnostics.Any(item => item.Id == "PORTIA224"));
    }

    [Theory]
    [InlineData("if (!a.IsSuccess) return a.Error;", true)]
    [InlineData("if (a.IsSuccess) return Result.Success;", false)]
    public void ShouldFollowSuccessGivenATypedConditionalResult(string guard, bool warns)
    {
        // Arrange
        var body = $"var a = await executor.ExecuteAsync(new Order(), o => AggregateOutcome.CommitOnSuccess(o.TryChange()), context, ct); {guard} return {Second};";

        // Act
        var diagnostics = Analyze(body);

        // Assert
        Assert.Equal(warns, diagnostics.Any(item => item.Id == "PORTIA224"));
    }

    [Fact]
    public void ShouldKeepTheCertainLoopErrorGivenTwoDifferentRepeatableSaves()
    {
        // Arrange
        const string body = $$"""
            if (context.Request.First)
            {
                foreach (var id in context.Request.Due ?? [])
                {
                    var a = {{ConditionalOrder}};
                    if (!a.IsSuccess) return a;
                }
                return Result.Success;
            }
            foreach (var id in context.Request.Due ?? [])
            {
                var b = {{Second}};
                if (!b.IsSuccess) return b;
            }
            return Result.Success;
            """;

        // Act
        var diagnostics = Analyze(body);

        // Assert
        var diagnostic = Assert.Single(diagnostics);
        Assert.Equal("PORTIA223", diagnostic.Id);
        Assert.Equal(Second[6..], Source(diagnostic.Location));
    }

    [Theory]
    [InlineData($"var order = new Order(); {FirstOnOrder}; return {FirstOnOrder};")]
    [InlineData($"var placed = {First}; if (!placed.IsSuccess) return placed; return {Second};")]
    [InlineData($"switch (context.Request.First) {{ case true: {First}; goto default; default: return {Second}; }}")]
    [InlineData($"switch (context.Request.First) {{ case true: {First}; break; default: {Second}; break; }} return {First};")]
    [InlineData($"while (context.Request.First) {{ {First}; return {Second}; }} return Result.Success;")]
    [InlineData($"{First}; return context.Request.First switch {{ true => {Second}, false => Result.Success }};")]
    public void ShouldRejectMultipleSavesGivenOneExecutionPath(string body)
    {
        // Arrange
        var source = body;

        // Act
        var diagnostics = Analyze(source);

        // Assert
        var diagnostic = Assert.Single(diagnostics, item => item.Id == "PORTIA218");
        Assert.Equal(DiagnosticSeverity.Error, diagnostic.Severity);
        Assert.Equal(2, diagnostic.AdditionalLocations.Count);
    }

    [Fact]
    public void ShouldReportBothCallSitesGivenRepeatedUseOfOneSaveHelper()
    {
        // Arrange
        const string helper = "ValueTask Save(Order order, IExecutionContext parent, CancellationToken token) => aggregateWriter.SaveAsync(order, parent, token);";
        const string body = "var order = new Order(); await Save(order, context, ct); await Save(order, context, default); return Result.Success;";

        // Act
        var diagnostics = Analyze(body, helper);

        // Assert
        var diagnostic = Assert.Single(diagnostics, item => item.Id == "PORTIA218");
        Assert.Equal(["Save(order, context, ct)", "Save(order, context, default)"], diagnostic.AdditionalLocations.Select(Source));
    }

    [Theory]
    [InlineData("orderId.ToString()")]
    [InlineData("\"same-stream\"")]
    public void ShouldRejectARepeatedSaveGivenAReachableNextIteration(string streamId)
    {
        // Arrange
        const string save = "aggregateWriter.SaveAsync(order, context, ct)";
        var body = $"foreach (var orderId in context.Request.Due ?? []) {{ var order = new Order({streamId}); await {save}; }} return Result.Success;";

        // Act
        var diagnostics = Analyze(body);

        // Assert
        var diagnostic = Assert.Single(diagnostics, item => item.Id == "PORTIA223");
        Assert.Equal(DiagnosticSeverity.Error, diagnostic.Severity);
        Assert.Equal(save, Source(diagnostic.Location));
    }

    [Theory]
    [InlineData($"foreach (var orderId in context.Request.Due ?? []) {{ return {First}; }} return Result.Success;")]
    [InlineData($"foreach (var orderId in context.Request.Due ?? []) {{ {First}; break; }} return Result.Success;")]
    [InlineData($"foreach (var orderId in new[] {{ Uuid.Empty }}) {{ {First}; }} return Result.Success;")]
    [InlineData($"do {{ {First}; }} while (false); return Result.Success;")]
    public void ShouldAllowOneSaveGivenALoopThatCannotRepeatIt(string body)
    {
        // Arrange
        var source = body;

        // Act
        var diagnostics = Analyze(source);

        // Assert
        Assert.DoesNotContain(diagnostics, item => item.Id is "PORTIA218" or "PORTIA223");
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
    [InlineData($"switch (context.Request.First) {{ case true: return {First}; default: return {Second}; }}")]
    [InlineData($"return context.Request.First switch {{ true => {First}, false => {Second} }};")]
    [InlineData($"switch (context.Request.First) {{ case true: {First}; break; default: {Second}; break; }} return Result.Success;")]
    [InlineData($"if (context.Request.First) {{ {First}; }} if (!context.Request.First) return {Second}; return Result.Success;")]
    [InlineData($"return {First};\n#pragma warning disable CS0162\nreturn {Second};")]
    [InlineData($"{First}; return await executor.ExecuteAsync(new Stock(), stock => AggregateOutcome.Discard(stock.Change()), context, ct);")]
    [InlineData($"try {{ {First}; }} catch (EventStreamConcurrencyException) {{ return {Second}; }} return Result.Success;")]
    [InlineData($"while (context.Request.First) {{ return {First}; }} return {Second};")]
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
        Assert.DoesNotContain(diagnostics, item => item.Id is "PORTIA218" or "PORTIA224");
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
    public void ShouldReportSynchronousDispatchGivenAScheduledCommand()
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
        _ = Assert.Single(diagnostics, item => item.Id == "PORTIA221");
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
        Assert.Empty(diagnostics.Where(item => item.Id is "PORTIA218" or "PORTIA219" or "PORTIA220" or "PORTIA221"));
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
    [InlineData(true, true, false, "Host")]
    public void ShouldKeepNewRulesQuietGivenAnIneligibleProject(bool commandBoundaries, bool layout, bool isTest, string role)
    {
        // Arrange
        const string body = $"writer.AppendAsync(default, 0, [], ct); await {Send}; while (context.Request.First) {{ {ConditionalOrder}; }} {First}; return {Second};";

        // Act
        var diagnostics = Analyze(body, commandBoundaries: commandBoundaries, layout: layout, isTest: isTest, role: role);

        // Assert
        Assert.DoesNotContain(diagnostics, item => item.Id is "PORTIA218" or "PORTIA219" or "PORTIA220" or "PORTIA221"
            or "PORTIA222" or "PORTIA223" or "PORTIA224" or "PORTIA225");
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
        bool scheduled = false,
        bool readOnly = false
    ) => ApplicationAnalyzerCompilation.Analyze("Shop.Core", new ApplicationBoundaryAnalyzer(),
        [
            ("Features/Orders/Commands/Place.cs", $$"""
                using Cntryl.Portia;
                namespace Shop.Core.Features.Orders.Commands;
                public sealed record Place(bool First, Uuid[]? Due = null) : IRequest{{(scheduled ? ", ISchedulable, IQueuable" : "")}}{{(readOnly ? ", IReadOnlyRequest" : "")}};
                public sealed record ReconcileChild(Uuid RequestId) : IRequest, IIdentifiedRequest, IQueuable;
                public sealed record ReconcileTotal : IRequest<int>;
                public sealed record ReadStock : IRequest, IReadOnlyRequest;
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
        public sealed class {{aggregate}}(string streamId = "{{aggregate}}") : Aggregate(Uuid.Empty, new EventStreamAddress("r", "a", streamId))
        {
            public Result Change() => Result.Success;
            public Result<bool> TryChange() => Result<bool>.Success(true);
        }
        """;
}
