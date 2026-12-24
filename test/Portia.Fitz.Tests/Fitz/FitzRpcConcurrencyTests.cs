namespace Cntryl.Portia;

/// <summary>Checks the per-worker concurrency Portia declares to Fitz.</summary>
public sealed class FitzRpcConcurrencyTests
{
    /// <summary>Fitz serves one call at a time unless the registration asks for more.</summary>
    /// <param name="returnsValue">Whether the request returns a value, which uses its own registration path.</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ShouldDeclareThirtyTwoConcurrentCallsGivenDefaultServer(bool returnsValue)
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var rpc = new RecordingRpcClient();
        using var bus = TestRequestBus.Create();
        var server = new FitzRpcRequestServer(rpc, bus.ScopeFactory);

        // Act
        await using var registration = returnsValue
            ? await server.RegisterAsync<RpcGetValue, int>(ct)
            : await server.RegisterAsync<RpcChangeValue>(ct);

        // Assert
        Assert.Equal(32U, Assert.Single(rpc.Concurrency));
    }

    /// <summary>The configured limit reaches Fitz through both registration paths.</summary>
    /// <param name="returnsValue">Whether the request returns a value, which uses its own registration path.</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ShouldDeclareConfiguredConcurrencyGivenServerLimit(bool returnsValue)
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var rpc = new RecordingRpcClient();
        using var bus = TestRequestBus.Create();
        var server = new FitzRpcRequestServer(rpc, bus.ScopeFactory, maxConcurrency: 4);

        // Act
        await using var registration = returnsValue
            ? await server.RegisterAsync<RpcGetValue, int>(ct)
            : await server.RegisterAsync<RpcChangeValue>(ct);

        // Assert
        Assert.Equal(4U, Assert.Single(rpc.Concurrency));
    }

    /// <summary>An unusable limit fails during setup rather than when the first worker registers.</summary>
    /// <param name="maxConcurrency">A value Fitz rejects.</param>
    [Theory]
    [InlineData(-1)]
    [InlineData(0)]
    [InlineData(1025)]
    public void ShouldRejectServerGivenConcurrencyOutsideFitzRange(int maxConcurrency)
    {
        // Arrange
        using var bus = TestRequestBus.Create();

        // Act
        var error = Record.Exception(() =>
            new FitzRpcRequestServer(new RecordingRpcClient(), bus.ScopeFactory, maxConcurrency: maxConcurrency));

        // Assert
        Assert.Equal("maxConcurrency", Assert.IsType<ArgumentOutOfRangeException>(error).ParamName);
    }

    /// <summary>Request concurrency leaves the framework's own status endpoints reading one status at a time.</summary>
    [Fact]
    public async Task ShouldDeclareOneCallAtATimeGivenProcessorStatusEndpoint()
    {
        // Arrange
        var rpc = new RecordingRpcClient();
        var services = new ServiceCollection();
        _ = new PortiaFitzBuilder(services.AddPortia()).AddRequestClients();
        await using var provider = services.BuildServiceProvider();
        await using var registrar = new FitzProcessorStatusRpcRegistrar(rpc,
            provider.GetRequiredService<IServiceScopeFactory>(),
            provider.GetRequiredService<RequestTransportCatalog>(), static () => "application");

        // Act
        await using var registration = await registrar.RegisterAsync(new WorkloadIdentity("processor"),
            TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(1U, Assert.Single(rpc.Concurrency));
    }

    /// <summary>The builder rejects a limit Fitz would refuse before anything connects.</summary>
    /// <param name="maxConcurrency">A value Fitz rejects.</param>
    [Theory]
    [InlineData(-1)]
    [InlineData(0)]
    [InlineData(1025)]
    public void ShouldRejectSetupGivenConcurrencyOutsideFitzRange(int maxConcurrency)
    {
        // Arrange
        var fitz = new PortiaFitzBuilder(new ServiceCollection().AddPortia());

        // Act
        var error = Record.Exception(() => fitz.UseRpcConcurrency(maxConcurrency));

        // Assert
        Assert.Equal("maxConcurrency", Assert.IsType<ArgumentOutOfRangeException>(error).ParamName);
    }

    /// <summary>Two parts of an application cannot silently override each other's limit.</summary>
    [Fact]
    public void ShouldRejectSetupGivenConflictingConcurrency()
    {
        // Arrange
        var fitz = new PortiaFitzBuilder(new ServiceCollection().AddPortia()).UseRpcConcurrency(4).UseRpcConcurrency(4);

        // Act
        var error = Record.Exception(() => fitz.UseRpcConcurrency(8));

        // Assert
        Assert.Contains("conflicting", Assert.IsType<InvalidOperationException>(error).Message, StringComparison.Ordinal);
    }

    /// <summary>Records what each registration declares. Fitz treats absent options as one call at a time.</summary>
    sealed class RecordingRpcClient : IRpcClient
    {
        internal List<uint> Concurrency { get; } = [];

#pragma warning disable RS0026
        public RpcCall CallStreamingAsync(string route, ReadOnlyMemory<byte> body, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public RpcCall CallStreamingAsync(
            string route,
            ReadOnlyMemory<byte> body,
            TimeSpan? timeout,
            CancellationToken ct = default
        ) => throw new NotSupportedException();
#pragma warning restore RS0026

        public Task<RpcWorkerRegistration> RegisterWorkerAsync(
            string pattern,
            Func<RpcRequest, IRpcResponseWriter, CancellationToken, ValueTask> handler,
            RpcWorkerOptions? options = null,
            CancellationToken ct = default
        )
        {
            Concurrency.Add((options ?? new RpcWorkerOptions()).MaxConcurrency);
            return Task.FromResult(new RpcWorkerRegistration(pattern, static _ => ValueTask.CompletedTask));
        }
    }
}
