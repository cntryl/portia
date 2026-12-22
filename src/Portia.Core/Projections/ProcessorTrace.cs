using System.Diagnostics;

namespace Cntryl.Portia;

// Times the reads between one pass's batches, so each batch's span can report what it waited for.
// A pass without a trace listener has none, which keeps idle passes free of tracing work.
sealed class ProcessorPassTrace
{
    readonly string _component;
    readonly string _runner;
    readonly int _configuredLimit;
    TimeSpan? _admission;
    long _reading = PortiaTelemetry.StartTimestamp();

    ProcessorPassTrace(string component, string runner, ProjectionRunOptions options)
    {
        _component = component;
        _runner = runner;
        _configuredLimit = options.ConfiguredBatchSize ?? options.MaxBatchSize;
        _admission = options.AdmissionWait;
    }

    internal static ProcessorPassTrace? Start(string component, string runner, ProjectionRunOptions options) =>
        PortiaTelemetry.IsTracing ? new ProcessorPassTrace(component, runner, options) : null;

    // Null when a filtered page held nothing for this processor, or when no listener samples the batch.
    internal ProcessorBatchTrace? StartBatch(IReadOnlyList<DomainEventRecord> records, int limit)
    {
        if (records.Count == 0)
            return null;

        var read = Stopwatch.GetElapsedTime(_reading);
        var admission = _admission;
        _admission = null;
        var activity = PortiaTelemetry.StartProcessorBatch(_component, _runner, records, limit, _configuredLimit,
            admission, read);

        if (activity is not null)
            return new ProcessorBatchTrace(this, activity, records[^1].Event.Metadata.OccurredOn);

        ResumeReading();
        return null;
    }

    internal void ResumeReading() => _reading = PortiaTelemetry.StartTimestamp();
}

// One batch's span. Entering a stage ends the one before it, so a stage that fails still reports its time.
sealed class ProcessorBatchTrace(ProcessorPassTrace pass, Activity activity, DateTimeOffset lastOccurrence) : IDisposable
{
    internal const string JournalStart = "portia.processor.journal_start.duration";
    internal const string StoreBegin = "portia.processor.store_begin.duration";
    internal const string Handler = "portia.processor.handler.duration";
    internal const string Commit = "portia.processor.commit.duration";

    string? _stage;
    long _entered;
    string _outcome = "fault";

    internal void Enter(string stage)
    {
        EndStage();
        _stage = stage;
        _entered = PortiaTelemetry.StartTimestamp();
    }

    internal void EndStage()
    {
        if (_stage is { } stage && activity.IsAllDataRequested)
            _ = activity.SetTag(stage, Stopwatch.GetElapsedTime(_entered).TotalSeconds);

        _stage = null;
    }

    // A batch that ends without settling threw where no outcome was decided.
    internal void Settle(string outcome) => _outcome = outcome;

    public void Dispose()
    {
        EndStage();
        PortiaTelemetry.FinishProcessorBatch(activity, _outcome, lastOccurrence);
        activity.Dispose();
        pass.ResumeReading();
    }
}
