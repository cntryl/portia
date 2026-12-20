namespace Cntryl.Portia;

enum RequestEnvelopeFailureKind
{
    Permanent,
    Retryable,
    NewerContractVersion
}
