namespace Cntryl.Portia;

static class FitzOperationalTransientFailures
{
    internal static bool IsRecognized(Exception exception) => exception switch
    {
        ConnectionException or RequestTimeoutException or TimeoutException => true,
        KvException { DomainCode: FitzErrorCodes.KvBusy or FitzErrorCodes.KvBackendError } => true,
        RpcException { DomainCode: FitzErrorCodes.RpcTimeout } => true,
        _ => false
    };

    internal static OperationalJournalTransientException Translate(Exception exception) =>
        new("Fitz reported a temporary operational journal failure.", exception);
}
