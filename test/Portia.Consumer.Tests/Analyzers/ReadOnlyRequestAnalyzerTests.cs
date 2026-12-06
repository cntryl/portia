using System.Globalization;
using Microsoft.CodeAnalysis;

namespace Cntryl.Portia.Consumer;

public sealed class ReadOnlyRequestAnalyzerTests
{
    [Fact]
    public void ShouldRejectWriteDependenciesGivenReadOnlyHandlers()
    {
        // Arrange
        const string source = """
                              using Cntryl.Portia;
                              using System.Collections.Generic;
                              using System.Threading;
                              using System.Threading.Tasks;
                              namespace App;
                              public record Read : IRequest<int>, IReadOnlyRequest;
                              public record Watch : IStreamRequest<int>, IReadOnlyRequest;
                              public sealed class Handler(IAggregateExecutor executor) : IRequestHandler<Read, int>
                              {
                                  public ValueTask<Result<int>> HandleAsync(IRequestContext<Read> context, CancellationToken ct) => throw null!;
                              }
                              public sealed class StreamHandler : IStreamRequestHandler<Watch, int>
                              {
                                  private IRequestBus Bus => throw null!;
                                  public IAsyncEnumerable<int> HandleAsync(IRequestContext<Watch> context, CancellationToken ct) => throw null!;
                              }
                              """;

        // Act
        var diagnostics = Analyze(source);

        // Assert
        var errors = diagnostics.Where(diagnostic => diagnostic.Id == "PORTIA034").ToArray();
        Assert.Equal(2, errors.Length);
        Assert.All(errors, diagnostic => Assert.Equal(DiagnosticSeverity.Error, diagnostic.Severity));
        Assert.Contains(errors, diagnostic => diagnostic.GetMessage(CultureInfo.InvariantCulture) is var message
            && message.Contains("'Handler'", StringComparison.Ordinal)
            && message.Contains("'IAggregateExecutor'", StringComparison.Ordinal));
        Assert.Contains(errors, diagnostic => diagnostic.GetMessage(CultureInfo.InvariantCulture) is var message
            && message.Contains("'StreamHandler'", StringComparison.Ordinal)
            && message.Contains("'IRequestBus'", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("IEventStore", "IDomainEventWriter")]
    [InlineData("IDomainEventWriter", "IDomainEventWriter")]
    [InlineData("IAggregateWriter", "IAggregateWriter")]
    public void ShouldRejectEventWriteCapabilityGivenReadOnlyHandler(string capability, string expected)
    {
        // Arrange
        var source = $$"""
                       using Cntryl.Portia;
                       using System.Threading;
                       using System.Threading.Tasks;
                       namespace App;
                       [AllowGetSideEffects] public record Read : IRequest, IReadOnlyRequest;
                       public sealed class Handler({{capability}} writer) : IRequestHandler<Read>
                       {
                           public ValueTask<Result> HandleAsync(IRequestContext<Read> context, CancellationToken ct) => throw null!;
                       }
                       """;

        // Act
        var diagnostics = Analyze(source);

        // Assert
        var error = Assert.Single(diagnostics, diagnostic => diagnostic.Id == "PORTIA034");
        Assert.Contains($"'{expected}'", error.GetMessage(CultureInfo.InvariantCulture), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("IProjectionStore")]
    [InlineData("Projection")]
    public void ShouldRejectWriteBatchGivenReadOnlyHandler(string store)
    {
        // Arrange
        var source = $$"""
                       using Cntryl.Portia;
                       using System.Threading;
                       using System.Threading.Tasks;
                       namespace App;
                       public record Read : IRequest, IReadOnlyRequest;
                       public sealed class Projection : IProjectionStore
                       {
                           public ValueTask<ProjectionCheckpoint> LoadCheckpointAsync(CheckpointIdentity id, CancellationToken ct = default) => throw null!;
                           public ValueTask<IProjectionBatch> BeginAsync(ProjectionBatchContext batch, CancellationToken ct = default) => throw null!;
                       }
                       public sealed class Handler({{store}} store, IProjectionBatch batch) : IRequestHandler<Read>
                       {
                           public async ValueTask<Result> HandleAsync(IRequestContext<Read> context, CancellationToken ct)
                           {
                               _ = await store.BeginAsync(null!, ct);
                               await batch.CommitAsync(default, ct);
                               return Result.Success;
                           }
                       }
                       """;

        // Act
        var diagnostics = Analyze(source);

        // Assert
        var errors = diagnostics.Where(diagnostic => diagnostic.Id == "PORTIA034").ToArray();
        Assert.Equal(2, errors.Length);
        Assert.Contains(errors, error => error.GetMessage(CultureInfo.InvariantCulture)
            .Contains("IProjectionStore.BeginAsync", StringComparison.Ordinal));
        Assert.Contains(errors, error => error.GetMessage(CultureInfo.InvariantCulture)
            .Contains("IProjectionBatch.CommitAsync", StringComparison.Ordinal));
    }

    [Fact]
    public void ShouldAllowReadCapabilitiesAndUnrelatedMethodsGivenReadOnlyHandler()
    {
        // Arrange
        const string source = """
                              using Cntryl.Portia;
                              using System.Threading;
                              using System.Threading.Tasks;
                              namespace App;
                              public record Read : IRequest, IReadOnlyRequest;
                              public sealed class AppReader
                              {
                                  public Task BeginAsync() => Task.CompletedTask;
                              }
                              public sealed class Handler(IDomainEventReader reader, IProjectionStore store, AppReader app) : IRequestHandler<Read>
                              {
                                  public async ValueTask<Result> HandleAsync(IRequestContext<Read> context, CancellationToken ct)
                                  {
                                      _ = await store.LoadCheckpointAsync(null!, ct);
                                      await app.BeginAsync();
                                      return Result.Success;
                                  }
                              }
                              """;

        // Act
        var diagnostics = Analyze(source);

        // Assert
        Assert.Empty(diagnostics);
    }

    [Theory]
    [InlineData("MapPortiaGet<Write, int>", "IRequest<int>")]
    [InlineData("MapPortiaGet<Write>", "IRequest")]
    [InlineData("MapPortiaGetStream<Write, int>", "IStreamRequest<int>")]
    [InlineData("MapPortiaGetSse<Write, int>", "IStreamRequest<int>")]
    public void ShouldRequireReadOnlyDeclarationGivenGetMapping(string mapping, string request)
    {
        // Arrange
        var source = $$"""
                       using Cntryl.Portia;
                       using Microsoft.AspNetCore.Routing;
                       namespace App;
                       public record Write : {{request}}, ICallable;
                       public static class Routes
                       {
                           public static void Map(IEndpointRouteBuilder app) => app.{{mapping}}("/");
                       }
                       """;

        // Act
        var diagnostics = Analyze(source);

        // Assert
        var error = Assert.Single(diagnostics, diagnostic => diagnostic.Id == "PORTIA035");
        Assert.Equal(DiagnosticSeverity.Error, error.Severity);
        Assert.Contains("'Write'", error.GetMessage(CultureInfo.InvariantCulture), StringComparison.Ordinal);
    }

    [Fact]
    public void ShouldAllowGetGivenReadOnlyAndAuditedRequests()
    {
        // Arrange
        const string source = """
                              using Cntryl.Portia;
                              using Microsoft.AspNetCore.Routing;
                              using System.Threading;
                              using System.Threading.Tasks;
                              namespace App;
                              public record Read : IRequest<int>, IReadOnlyRequest, ICallable;
                              public record Watch : IStreamRequest<int>, IReadOnlyRequest, ICallable;
                              [AllowGetSideEffects] public record Audit : IRequest<int>, ICallable;
                              public sealed class AuditHandler(IRequestBus bus) : IRequestHandler<Audit, int>
                              {
                                  public ValueTask<Result<int>> HandleAsync(IRequestContext<Audit> context, CancellationToken ct) => throw null!;
                              }
                              public static class Routes
                              {
                                  public static void Map(IEndpointRouteBuilder app)
                                  {
                                      app.MapPortiaGet<Read, int>("/read");
                                      app.MapPortiaGet<Audit, int>("/audit");
                                      app.MapPortiaGetStream<Watch, int>("/watch");
                                      app.MapPortiaGetSse<Watch, int>("/events");
                                  }
                              }
                              """;

        // Act
        var diagnostics = Analyze(source);

        // Assert
        Assert.Empty(diagnostics);
    }

    [Fact]
    public void ShouldRejectInheritedWriteMemberGivenReadOnlyHandler()
    {
        // Arrange
        const string source = """
                              using Cntryl.Portia;
                              using System.Threading;
                              using System.Threading.Tasks;
                              namespace App;
                              public record Read : IRequest, IReadOnlyRequest;
                              public abstract class BaseHandler
                              {
                                  protected void Dispatch(IRequestBus bus) { }
                              }
                              public sealed class Handler : BaseHandler, IRequestHandler<Read>
                              {
                                  public ValueTask<Result> HandleAsync(IRequestContext<Read> context, CancellationToken ct) => throw null!;
                              }
                              """;

        // Act
        var diagnostics = Analyze(source);

        // Assert
        var error = Assert.Single(diagnostics, diagnostic => diagnostic.Id == "PORTIA034");
        Assert.Contains("'IRequestBus'", error.GetMessage(CultureInfo.InvariantCulture), StringComparison.Ordinal);
    }

    [Fact]
    public void ShouldRejectWriteDependencyGivenClosedGenericReadHandlerRegistration()
    {
        // Arrange
        const string source = """
                              using Cntryl.Portia;
                              using System.Threading;
                              using System.Threading.Tasks;
                              namespace App;
                              public record Read : IRequest, IReadOnlyRequest;
                              public record Command : IRequest;
                              public sealed class Handler<T>(IRequestBus bus) : IRequestHandler<T> where T : IRequest
                              {
                                  public ValueTask<Result> HandleAsync(IRequestContext<T> context, CancellationToken ct) => throw null!;
                              }
                              public static class Bootstrap
                              {
                                  public static void Register(PortiaBuilder portia)
                                  {
                                      portia.AddRequestHandler<Handler<Read>>();
                                      portia.AddRequestHandler<Handler<Command>>();
                                  }
                              }
                              """;

        // Act
        var diagnostics = Analyze(source);

        // Assert
        var error = Assert.Single(diagnostics, diagnostic => diagnostic.Id == "PORTIA034");
        Assert.Contains("'IRequestBus'", error.GetMessage(CultureInfo.InvariantCulture), StringComparison.Ordinal);
    }

    static IReadOnlyList<Diagnostic> Analyze(string source) =>
        GeneratorCompilation.Diagnostics(source, new ReadOnlyRequestAnalyzer());
}
