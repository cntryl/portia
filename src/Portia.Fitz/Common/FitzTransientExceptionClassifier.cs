namespace Cntryl.Portia;

sealed class FitzTransientExceptionClassifier : ITransientExceptionClassifier
{
    public string? Classify(Exception exception) => exception switch
    {
        RequestTimeoutException => nameof(RequestTimeoutException),
        ConnectionException => nameof(ConnectionException),
        TimeoutException => nameof(TimeoutException),
        KvException { DomainCode: FitzErrorCodes.KvBusy or FitzErrorCodes.KvBackendError } => "fitz_kv_transient",
        RpcException { DomainCode: FitzErrorCodes.RpcTimeout } => "fitz_rpc_timeout",
        _ => null
    };
}
