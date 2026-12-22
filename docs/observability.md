# Observability

Portia's core packages emit dependency-free diagnostics through `ActivitySource`, `Meter`, and
source-generated `ILogger` calls. The activity source and meter are both named `Cntryl.Portia`; the
telemetry contract version is `2.0.0`.

Applications can subscribe directly, or reference the optional `Cntryl.Portia.OpenTelemetry` package and add
all three signals to the standard OpenTelemetry hosting pipeline in one call:

```csharp
builder.Services.AddOpenTelemetry()
    .WithPortia()
    .WithTracing(tracing => tracing.AddOtlpExporter())
    .WithMetrics(metrics => metrics.AddOtlpExporter())
    .WithLogging(logging => logging.AddOtlpExporter());
```

`WithPortia()` is idempotent. It registers Portia's source and meter and enables the standard
`ILogger` bridge; the application continues to own resources, sampling, filtering, exporters,
endpoints, and credentials. No other Portia package references OpenTelemetry.

## Trace contract and budget

Portia emits three request activities, two aggregate activities, and one processor activity:

- `portia.request.send` (`Producer`)
- `portia.request.process` (`Consumer`)
- `portia.request.execute` (`Internal`)
- `portia.aggregate.load {Type}` and `portia.aggregate.append {Type}` (`Internal`), where `{Type}` is
  the aggregate's class name. They are children of the current activity, normally the execute span.
- `portia.processor.batch {Processor}` (`Consumer`), where `{Processor}` is the registered name of a
  projector or reactor. One span covers each batch that has events, whether it commits or fails.

Local and HTTP dispatch create one execute span. MCP tool calls, resource reads, and prompt gets add
one bounded `process` span around the ingress operation, with the dispatched request's `execute`
span as its child. Their request names come from registered tool discriminators, resource templates,
or prompt names; unmatched resource and prompt requests use `unknown`. RPC creates a send -> process
-> execute chain in one trace. Queue, notice, and schedule producers end their send span before delivery; every delivery,
retry, or schedule firing starts a distinct root trace linked to the producer context, with at most
one process span and one execute child. Queue retries never parent their next attempt, notice fanout
does not create a wide producer trace, and recurring schedules never extend an earlier firing.
Linked deliveries remain roots even when an unrelated activity is ambient. Fitz wire trace context is
marked remote at ingress so parent-based samplers distinguish received context from local activity.

Polling, idle passes, reservation renewal, acknowledgement, retry delay, tenant scans,
reconciliation, assignment, and hosted-service lifecycle create no spans. Span volume therefore
follows committed work, not the number of workloads or how often they poll. Envelopes propagate
only W3C `traceparent` and optional `tracestate`; baggage is not propagated.

`WithPortia()` subscribes to Portia's telemetry only. To add the Fitz client's, call
`AddSource("Cntryl.Fitz")` and `AddMeter("Cntryl.Fitz")`. That client creates a span for each operation,
including the lease renewals and coordination writes an idle worker makes, and those start their own
traces. Sample root traces on workers, or add only the meter.
[Cassie instrumentation](cassie-projections.md#diagnostics-and-connection-options) registers separately.

Aggregate activities carry the aggregate type, operation, event count, and outcome, plus the expected
version on an append. They never carry an identifier. Request activities use these ordered attributes:

- `portia.request.name`: startup-bounded generated discriminator
- `portia.transport.name`: `local`, `http`, `rpc`, `queue`, `notice`, `schedule`, or a bounded custom shape
- `messaging.system=fitz` and `messaging.operation.type=send|process` only when the adapter knows both facts
- `portia.outcome`: final bounded outcome

Portia never adds payloads, tokens, claims, request IDs, routes, or `RequestError.Message` to telemetry.
Requested cancellation records `canceled` without error status or an exception event; so does a
stream whose consumer stops enumerating early, unless disposing the stream then fails. A consumer
that throws while handling an item also stops early: the request itself did not fail, so the
consumer's failure belongs to the consumer's own telemetry (an HTTP stream records it as a runner
fault). Expected
`RequestError` values record their bounded kind and error status without the business message.
Unexpected failures, including unrequested cancellation, record `fault`, error status, and the full
exception event when the activity was sampled for data.
An unrelated exception remains a fault even if the caller token was also canceled. Stream
preflight exceptions retain their exception event and every started request balances the active count.

### Processor batches

A batch span is current while its handler runs, so requests, aggregate operations, and database calls
the handler starts are its children. It is always the root of its own trace, even under an unrelated
ambient activity. It links to the traces that recorded its events, so a reaction leads back to the
command that caused it, including one on another host. Each distinct source trace is linked once, up
to 32.

| Attribute | Meaning |
|---|---|
| `portia.component.name`, `portia.runner.name` | The registered processor, and `projector` or `reactor` |
| `portia.processor.event.count` | Events in the batch |
| `portia.processor.batch.limit` | The batch limit in effect, after host pressure, recovery, or isolation of a failed batch |
| `portia.processor.batch.configured_limit` | The registered `MaxBatchSize` |
| `portia.processor.link.omitted_count` | Source traces beyond the link limit, when there are any |
| `portia.processor.lag` | Age in seconds of the batch's last event when the span ended |
| `portia.outcome` | `success`, `fault`, `canceled`, or `commit_unknown` |

The time spent in each stage is an attribute in seconds. A stage the batch never reached is absent,
so the last one present on a failed batch is where it failed.

| Attribute | Stage |
|---|---|
| `portia.processor.admission.duration` | The pass's wait for a permit, on its first batch only. It ended before the span started. |
| `portia.processor.source_read.duration` | Reading the batch's events. It ended before the span started. |
| `portia.processor.journal_start.duration` | Recording the durable attempt, when operations are enabled |
| `portia.processor.store_begin.duration` | Opening a projector's store batch, including any wait for a connection |
| `portia.processor.handler.duration` | The application's handler |
| `portia.processor.commit.duration` | Committing progress, and a projector's rows and journal confirmation |

A failed batch has error status but no exception event, because exception messages can contain
application data. The runner's log has the exception. A reactor batch that fails on one event has a
`fault` span, followed by one span for each event as it is retried alone. When a projector's rows
commit but its journal confirmation fails, the span reports `fault` and the batch metric `success`.

## Instruments

Durations use monotonic seconds. Hot-path measurements use fixed tag order and at most three
dimensions.

| Instrument | Kind | Unit | Dimensions |
|---|---|---:|---|
| `portia.request.duration` | Histogram | `s` | `portia.request.name`, `portia.transport.name`, `portia.outcome` |
| `portia.request.active` | UpDownCounter | `{request}` | `portia.request.name`, `portia.transport.name` |
| `portia.request.delivery.count` | Counter | `{delivery}` | `portia.request.name`, `portia.transport.name`, `portia.outcome` |
| `portia.authorization.duration` | Histogram | `s` | `portia.component.name`, `portia.stage`, `portia.outcome` |
| `portia.guard.duration` | Histogram | `s` | `portia.component.name`, `portia.outcome` |
| `portia.transport.operation.duration` | Histogram | `s` | `portia.transport.name`, `portia.operation`, `portia.outcome` |
| `portia.transport.trace_context.invalid` | Counter | `{request}` | `portia.transport.name` |
| `portia.aggregate.operation.duration` | Histogram | `s` | `portia.operation`, `portia.outcome` |
| `portia.aggregate.event.count` | Counter | `{event}` | `portia.operation` |
| `portia.event_store.operation.duration` | Histogram | `s` | `portia.operation`, `portia.scope`, `portia.outcome` |
| `portia.event_store.event.count` | Counter | `{event}` | `portia.operation`, `portia.scope` |
| `portia.processor.batch.duration` | Histogram | `s` | `portia.component.name`, `portia.runner.name`, `portia.outcome` |
| `portia.processor.event.count` | Counter | `{event}` | `portia.component.name`, `portia.runner.name` |
| `portia.processor.lag` | Histogram | `s` | `portia.component.name`, `portia.runner.name` |
| `portia.journal.write.duration` | Histogram | `s` | `portia.component.name`, `portia.transition`, `portia.outcome` |
| `portia.journal.record.size` | Histogram | `By` | `portia.component.name`, `portia.transition` |
| `portia.admission.queue.duration` | Histogram | `s` | `portia.dependency` |
| `portia.admission.decision` | Counter | `{decision}` | `portia.reason` |
| `portia.admission.target` | Gauge | `{pass}` | none |
| `portia.admission.maximum` | Gauge | `{pass}` | none |
| `portia.admission.memory_paused` | Gauge | none | none |
| `portia.read_cache.operation` | Counter | `{operation}` | `portia.cache.name`, `portia.operation` |
| `portia.tenant_directory.operation.duration` | Histogram | `s` | `portia.operation`, `portia.phase`, `portia.outcome` |
| `portia.tenant_directory.event.count` | Counter | `{event}` | `portia.operation`, `portia.phase`, `portia.outcome` |
| `portia.tenant_directory.active.count` | Histogram | `{tenant}` | `portia.operation`, `portia.phase`, `portia.outcome` |
| `portia.workload.active` | UpDownCounter | `{workload}` | `portia.component.name`, `portia.scope` |
| `portia.workload.ready` | UpDownCounter | `{workload}` | `portia.component.name`, `portia.scope` |
| `portia.worker.failure` | Counter | `{failure}` | `portia.runner.name`, `portia.stage` |
| `portia.worker.restart` | Counter | `{restart}` | `portia.runner.name`, `portia.stage` |
| `portia.fleet.assignment.active` | UpDownCounter | `{assignment}` | `portia.scope` |
| `portia.fleet.lease.active` | UpDownCounter | `{lease}` | `portia.scope` |
| `portia.fleet.lease.event` | Counter | `{event}` | `portia.scope`, `portia.outcome` |

Fitz append duration uses `portia.outcome=unknown` when Portia cannot confirm a requested commit.
An append confirmed by readback contributes to the successful duration and event count.

An owned workload contributes to `portia.workload.ready` after its initial catch-up reaches idle
and its wakeup subscription is established, when a notifier is configured. It leaves both workload
counts when ownership ends.

Journal transitions are `ownership-acquisition`, `attempt-start`, `reactor-completion`,
`projector-confirmation`, `failure-recording`, and `journal-transition` for the rest. Each write
attempt records its duration, with the outcome `conflict` when another owner or revision won. Record
size counts the bytes a successful Fitz write stored, not the history it kept. It grows with the
batch, so growth at a steady batch size means a record is carrying something it should not.

Fleet lease events are `granted`, `released`, `unconfirmed` when a release could not be confirmed, or
`lost`.

Admission records a queue duration only for work that had to wait. `portia.dependency` is what held
it back when it joined the queue: a dependency at its limit, or `worker` when the worker's own limit
was reached. A worker that hosts processors publishes its target, its maximum, and whether critical
memory has paused admission (`1`) once a second.

Delivery outcomes are closed by transport. RPC records `completed` only after the response is
written. Queue records exactly one of `completed`, `abandoned`, `terminal`, `canceled`, or `fault`
per reservation. Notice and schedule record exactly one of `completed` or `lost`; malformed
envelopes and failed dispatches are lost.

Read cache operations record `miss` for a newly tracked load, `shared-load` for joining that load,
`hit` for an unexpired retained value, `bypass` for an untracked load at the pending limit, and
`eviction` for a value removed at lookup expiry or when the cache reaches its retention limit.

Registered request and component names are startup-bounded. Never use tenant, aggregate, partition,
worker, request, correlation, or execution IDs; concrete routes; exception types or messages;
payload values; or arbitrary reasons as metric values. Processor lag is based on the last committed
event occurrence and clamped to zero. Only a committed batch records lag and processed events; a failed
batch records only its duration and outcome.

## Log catalog

| Event | Level | Meaning |
|---:|---|---|
| 1001 | Debug | fleet assignment lifecycle |
| 1002 | Error | swallowed unexpected background fault, with the full exception |
| 1003 | Debug | workload lifecycle |
| 1004 | Warning | irrecoverably lost one-way delivery |
| 1005 | Warning | terminal queue delivery returned unacknowledged to its transport |
| 1101 | Error | Fitz partition termination timeout |

Queue and notification runners retain their existing process span through disposition and cleanup
logging. Events 1002, 1004 and 1005 emitted for a dispatched delivery correlate to that process,
including under an unrelated ambient caller. Execute spans end when handler execution ends;
process duration additionally includes acknowledgment or abandonment, terminal callbacks and scope cleanup.
This extends an existing span's lifetime and adds no spans. The runner restores the caller's
ambient activity before processing another delivery. An RPC delivery owns its own
process lifetime. Invalid envelopes are handled by the runner before dispatch.

Routine success, retry, and abandonment are silent. Expected actor or request failures are not
worker faults. Application exception text can enter event 1002, event 1101, and sampled trace
exception events; applications should therefore avoid secrets in exception messages and apply
their normal log and trace filtering policy.

The MCP SDK also emits an error log containing the full resource URI when a resource read fails
([SDK 2.4.0 source](https://github.com/modelcontextprotocol/csharp-sdk/blob/v2.4.0/src/ModelContextProtocol.Core/Server/McpServerImpl.cs#L1236-L1245)).
The host owns logging filters and exporters, so keep sensitive identifiers out of resource URIs or
redact/filter that SDK category before exporting logs.

Scheduled actor validation is the exception to silent retry: each thrown exception or transient
result records a validation-stage worker fault. A firing is tried at most three times, with one- and
two-second delays, and is recorded lost once after permanent rejection or exhaustion.

## Verified Prometheus dashboards

These expressions are qualified against **Prometheus 3.15.0** and the **OpenTelemetry OTLP
exporter 1.19.1**, using metrics-specific HTTP/protobuf export, cumulative temporality and
`UnderscoreEscapingWithSuffixes` translation. Other exporters/backends need their own name check.
The Prometheus receiver must enable OTLP ingestion (`--web.enable-otlp-receiver`) with underscore
translation.

The tested C# configuration is:

```csharp
using var metrics = Sdk.CreateMeterProviderBuilder()
    .AddMeter("Cntryl.Portia")
    .AddView("portia.request.duration", new ExplicitBucketHistogramConfiguration
    { Boundaries = [0.001, 0.01, 0.1, 1, 10] })
    .AddView("portia.processor.lag", new ExplicitBucketHistogramConfiguration
    { Boundaries = [0.1, 1, 10, 60, 300] })
    .AddOtlpExporter((exporter, reader) =>
    {
        exporter.Protocol = OtlpExportProtocol.HttpProtobuf;
        exporter.Endpoint = new Uri("http://127.0.0.1:49090/api/v1/otlp/v1/metrics");
        reader.TemporalityPreference = MetricReaderTemporalityPreference.Cumulative;
        reader.PeriodicExportingMetricReaderOptions.ExportIntervalMilliseconds = 1000;
    }).Build();
```

The full endpoint includes `/api/v1/otlp/v1/metrics`; a signal-specific exporter must not be given
only the OTLP base URL. Explicit histogram buckets match this qualification. Portia's instrument
advice remains available for applications selecting their own wider production buckets.

| Panel | Verified PromQL |
|---|---|
| Throughput | `sum(rate(portia_request_duration_seconds_count[1m]))` |
| Request p95 | `histogram_quantile(0.95, sum by (le) (rate(portia_request_duration_seconds_bucket[1m])))` |
| Expected refusals (cumulative count) | `sum(portia_request_duration_seconds_count{portia_outcome=~"validation\|unauthorized\|forbidden\|not_found\|conflict"})` |
| Requested cancellations (cumulative count) | `sum(portia_request_duration_seconds_count{portia_outcome="canceled"})` |
| Unexpected faults (cumulative count) | `sum(portia_request_duration_seconds_count{portia_outcome="fault"})` |
| Mean observed commit age (cumulative) | `sum(portia_processor_lag_seconds_sum) / sum(portia_processor_lag_seconds_count)` |
| Commit-age p95 | `histogram_quantile(0.95, sum by (le) (rate(portia_processor_lag_seconds_bucket[1m])))` |
| Active requests/workloads | `sum(portia_request_active)` / `sum(portia_workload_active)` |
| Worker failures/restarts (cumulative) | `sum(portia_worker_failure_total)` / `sum(portia_worker_restart_total)` |

For operational refusal/cancellation/fault rates, apply `rate(...[1m])` to the selected count
series before summing. To split by operation, retain `portia_request_name` in the aggregation;
quantiles also retain `le`. Five minutes is a useful wider production window; this controlled
workload uses one minute. Counter panels grow monotonically; active UpDownCounters translate
into gauge-like series and are summed directly, never interpreted as counters.

Expected refusals and requested cancellation are separate from unexpected worker/infrastructure
faults. An optional broader non-success panel must be named explicitly; applications own alert
policy and should not count every refusal as a worker fault.

`portia.processor.lag` is a **histogram of event age observed at committed batches**. The qualified
mean is about five seconds; p95 is about 9.55 seconds because it is interpolated within explicit
histogram buckets, not an exact event-age gauge. For a rolling mean use rates of `_sum` and
`_count` with the same window. Idle or failed processors add no lag observations: a rolling mean
or quantile can be absent/NaN, while a cumulative mean retains historical observations. Neither
proves current backlog nor detects a stalled worker. There is no scalar `portia_processor_lag_seconds`
series to `max`; preserve the instrument's histogram semantics.
