namespace Cntryl.Portia;

sealed class OperationalJournalSizeException(Exception? cause)
    : InvalidOperationException("An operational journal request exceeded the storage size limit.", cause)
{
    internal const string Reason = "journal_size_limit";

    internal static OperationalJournalSizeException Refused(Exception? cause = null) => new(cause);
}

sealed class OperationalJournalConfigurationException(string transition, OperationalJournalSizeException cause)
    : InvalidOperationException(
        $"The Fitz frame or KV limits prevent {transition}. Check the client's and broker's frame sizes before restarting the workload.",
        cause);
