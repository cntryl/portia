namespace Cntryl.Portia;

sealed class FitzTransientExceptionClassifier : ITransientExceptionClassifier
{
    public string? Classify(Exception exception)
    {
        if (!FitzOperationalTransientFailures.IsRecognized(exception))
            return null;

        return exception switch
        {
            RequestTimeoutException => nameof(RequestTimeoutException),
            ConnectionException => nameof(ConnectionException),
            TimeoutException => nameof(TimeoutException),
            KvException => "fitz_kv_transient",
            RpcException => "fitz_rpc_timeout",
            _ => null
        };
    }
}
