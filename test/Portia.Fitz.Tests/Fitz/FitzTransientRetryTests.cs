namespace Cntryl.Portia;

/// <summary>Fitz classifies a broker request timeout as a retryable provider failure.</summary>
public sealed class FitzTransientRetryTests
{
    /// <summary>A recognized timeout wrapping a fatal exception is never eligible for a provider retry.</summary>
    [Fact]
    public void ShouldRejectRetryGivenFatalCauseOfProviderTimeout()
    {
        // Arrange
        var timeout = new TimeoutException("request failed", new InsufficientExecutionStackException());

        // Act
        var reason = PortiaRetry.RetryReason(timeout, [new FitzTransientExceptionClassifier()]);

        // Assert
        Assert.Null(reason);
    }

    /// <summary>Only temporary Fitz conditions are recognized, so a refused write is not repeated blindly.</summary>
    /// <param name="kind">The provider failure to classify.</param>
    /// <param name="expected">The bounded retry reason, or null when the failure is not recognized.</param>
    [Theory]
    [InlineData("busy", "fitz_kv_transient")]
    [InlineData("backend", "fitz_kv_transient")]
    [InlineData("connection", nameof(ConnectionException))]
    [InlineData("rpc-timeout", "fitz_rpc_timeout")]
    [InlineData("conflict", null)]
    public void ShouldRecognizeTemporaryConditionGivenFitzFailure(string kind, string? expected)
    {
        // Arrange
        Exception failure = kind switch
        {
            "busy" => new KvException("KV is busy", "KV_BUSY", domainCode: FitzErrorCodes.KvBusy),
            "backend" => new KvException("KV backend unavailable", "KV_BACKEND", domainCode: FitzErrorCodes.KvBackendError),
            "connection" => new ConnectionException("connection lost"),
            "rpc-timeout" => new RpcException("request timed out", "RPC_TIMEOUT", status: null,
                domainCode: FitzErrorCodes.RpcTimeout),
            "conflict" => new KvException("resource locked", "TX_CONFLICT", domainCode: FitzErrorCodes.KvIsolationConflict),
            _ => throw new ArgumentOutOfRangeException(nameof(kind))
        };

        // Act
        var reason = new FitzTransientExceptionClassifier().Classify(failure);

        // Assert
        Assert.Equal(expected, reason);
    }

    /// <summary>The transient Fitz request is retried in a fresh unit of work.</summary>
    [Fact]
    public async Task ShouldRetryBootstrapWorkGivenFitzRequestTimeout()
    {
        // Arrange
        var services = new ServiceCollection();
        _ = services.AddPortia().AddFitz(new ClientConfig(new Uri("ws://127.0.0.1:1/ws")));
        await using var provider = services.BuildServiceProvider();
        var attempts = 0;

        // Act
        var result = await PortiaRetry.RunAsync(provider, (_, _) =>
        {
            if (attempts++ == 0)
                throw new Cntryl.Fitz.RequestTimeoutException("The broker did not answer in time.");

            return ValueTask.FromResult(Result.Success);
        }, new PortiaRetryOptions { InitialDelay = TimeSpan.Zero }, ct: TestContext.Current.CancellationToken);

        // Assert
        Assert.True(result.IsSuccess);
        Assert.Equal(2, attempts);
    }
}
