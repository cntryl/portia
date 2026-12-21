using System.Data.Common;

namespace Cntryl.Portia;

/// <summary>Verifies the caller-visible distinction between unavailable infrastructure and unresolved work.</summary>
public sealed class RequestDependencyFaultTests
{
    /// <summary>The provider's transient database classification applies in both unary request shapes.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ShouldReturnUnavailableGivenTransientDatabaseFault(bool query)
    {
        // Arrange
        var exception = new DatabaseFault(true);
        var fault = new InjectedFault(exception);
        using var host = CreateHost(fault);
        var ct = TestContext.Current.CancellationToken;

        // Act
        var error = query
            ? (await host.Bus.SendAsync(new ReadDependency(), RequestActor.System, ct: ct)).Error
            : (await host.Bus.SendAsync(new WriteDependency(), RequestActor.System, ct: ct)).Error;

        // Assert
        Assert.Equal(RequestErrorKind.Unavailable, error?.Kind);
        Assert.True(error?.IsTransient);
        Assert.DoesNotContain(exception.Message, error?.Message ?? string.Empty, StringComparison.Ordinal);
        Assert.Equal(1, fault.Calls);
    }

    /// <summary>A permanent fault, an unclassified timeout, or an unconfirmed commit retains its original exception.</summary>
    [Theory]
    [InlineData("database")]
    [InlineData("timeout")]
    [InlineData("commit")]
    public async Task ShouldPreserveExceptionGivenFaultWithoutTemporaryDependencyOutcome(string kind)
    {
        // Arrange
        Exception exception = kind switch
        {
            "database" => new DatabaseFault(false),
            "timeout" => new TimeoutException("Unclassified timeout"),
            _ => new EventStreamCommitUnknownException("Commit reply lost", new DatabaseFault(true))
        };
        var fault = new InjectedFault(exception);
        using var host = CreateHost(fault);
        var ct = TestContext.Current.CancellationToken;

        // Act
        var failure = await Record.ExceptionAsync(async () => await host.Bus.SendAsync(new WriteDependency(), RequestActor.System, ct: ct));

        // Assert
        Assert.Same(exception, failure);
        Assert.Equal(1, fault.Calls);
    }

    /// <summary>Caller cancellation takes precedence over a transient database fault.</summary>
    [Fact]
    public async Task ShouldPreserveCancellationGivenTransientFaultAfterCallerCancels()
    {
        // Arrange
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var fault = new InjectedFault(new DatabaseFault(true), cancellation.Cancel);
        using var host = CreateHost(fault);

        // Act
        var failure = await Record.ExceptionAsync(async () => await host.Bus.SendAsync(new WriteDependency(), RequestActor.System,
            ct: cancellation.Token));

        // Assert
        var canceled = Assert.IsAssignableFrom<OperationCanceledException>(failure);
        Assert.Equal(cancellation.Token, canceled.CancellationToken);
        Assert.Equal(1, fault.Calls);
    }

    static TestRequestBus CreateHost(InjectedFault fault) => TestRequestBus.Create(
        register: builder => builder.AddRequestHandler<WriteDependencyHandler>().AddRequestHandler<ReadDependencyHandler>(),
        configure: services => services.AddSingleton(fault));

    internal sealed record ReadDependency : IRequest<int>, IReadOnlyRequest;

    internal sealed record WriteDependency : IRequest;

    internal sealed class ReadDependencyHandler(InjectedFault failure) : IRequestHandler<ReadDependency, int>
    {
        public ValueTask<Result<int>> HandleAsync(IRequestContext<ReadDependency> context, CancellationToken ct) =>
            throw failure.OnCall();
    }

    internal sealed class WriteDependencyHandler(InjectedFault failure) : IRequestHandler<WriteDependency>
    {
        public ValueTask<Result> HandleAsync(IRequestContext<WriteDependency> context, CancellationToken ct) =>
            throw failure.OnCall();
    }

    internal sealed class InjectedFault(Exception exception, Action? beforeFault = null)
    {
        public int Calls { get; private set; }

        internal Exception OnCall()
        {
            Calls++;
            beforeFault?.Invoke();
            return exception;
        }
    }

    sealed class DatabaseFault(bool isTransient) : DbException("Private provider failure")
    {
        public override bool IsTransient => isTransient;
    }
}
