# Measure journal and worker recovery

Use the direct benchmark for journal operation cost and the hosted benchmark for end-to-end recovery.
The hosted benchmark measures actual Portia projector passes and operator status queries with
a synchronous Fitz projection, journal, and lease coordination. Each run creates a separate Fitz
realm for each row. Use a dedicated, disposable broker with local disk storage.

## Build and run

Use the same .NET 11 SDK, OS, hardware, and broker image tag for every run in a comparison.
Use a fresh broker data directory for each process. Record the container image digest, storage
mount type, and broker config along with the machine and SDK details; hold them constant. Run Fitz
from `ghcr.io/cntryl/fitz:latest` so a new latest image can break the benchmark. The
example uses Docker's local writable layer and disables Fitz authentication on a loopback port.

```sh
fitz_tag="${FITZ_TEST_IMAGE:-ghcr.io/cntryl/fitz:latest}"
docker pull "$fitz_tag"
fitz_image="$(docker image inspect --format '{{index .RepoDigests 0}}' "$fitz_tag")"

docker run --rm -d --name portia-journal-benchmark -p 127.0.0.1:40939:4090 \
  -e OTEL_ENABLED=false -e FITZ_ADMIN_AUTH_MODE=open -e FITZ_AUTH_REQUIRED=false -e FITZ_HTTP_PORT=4090 \
  -e FITZ_STORAGE_MODE=local -e FITZ_STORAGE_PATH=/data/fitz -e FITZ_TCP_ENABLED=false \
  "$fitz_tag"

dotnet build bench/Portia.Benchmarks -c Release
revision="$(git rev-parse HEAD)"
mkdir -p artifacts/operational-worker
cp bench/Portia.Benchmarks/bin/Release/net11.0/Portia.Benchmarks.deps.json \
  "artifacts/operational-worker/$revision.deps.json"
dotnet --info > "artifacts/operational-worker/$revision.dotnet.txt"

PORTIA_OPERATIONAL_WORKER=run \
FITZ_TEST_ENDPOINT=ws://127.0.0.1:40939/ws \
PORTIA_OPERATIONAL_WORKER_ARTIFACT="artifacts/operational-worker/$revision-01.json" \
PORTIA_OPERATIONAL_WORKER_COMMIT="$revision" \
PORTIA_OPERATIONAL_WORKER_SDK="$(dotnet --version)" \
PORTIA_OPERATIONAL_WORKER_BROKER="$fitz_image" \
PORTIA_OPERATIONAL_WORKER_MACHINE="CPU model, RAM, disk and host identifier" \
  dotnet bench/Portia.Benchmarks/bin/Release/net11.0/Portia.Benchmarks.dll

docker stop portia-journal-benchmark
```

For a setup and correctness smoke, use `PORTIA_OPERATIONAL_WORKER=smoke`. This runs one
workload with four retained receipts and two healthy events. A full run covers the cross product
of 4 and 128 retained receipts with 1 and 8 independent workloads. Each workload has its own
source and native projection route. It gets 20 healthy events, followed by one event while a
shared application dependency is unavailable. Workers exhaust their transient retry budgets with
the broker still available. The dependency reopens only after all workloads are blocked. An
operator then previews, approves, and queues exact repairs while status queries continue.

## Read the artifacts

Each row records phase elapsed time, native commit and status query latency samples, p50/p95/p99,
commit throughput, retry starts, and worker checkpoint and journal call counts. Publish to
commit latency starts just before the append. For the outage event it includes the outage and
the operator delay. Recovery elapsed time starts when approval and queueing begin and ends when
repaired projection and journal state have been verified. Outage retry starts are the repeated
failed attempts after the first failure. Polls that did not invoke a retry contribute to pass
counts.

Worker journal reads and compare-and-exchange calls are logical store operations. Native
checkpoint loads count explicit reads and native batches count opens that include a checkpoint
read. Per-pass averages include empty and blocked passes between observations. The journal byte
count is the exact Fitz JSON encoding of successful worker document writes, reconstructed
outside each measured phase. It excludes keys, indexing, protocol overhead, and separate
operator operations. Status queries use the application request bus, sample native progress and
journal evidence, and run every 50 ms per workload as capacity allows. The readiness query before each phase is excluded from the latency distribution. At the phase
boundary, the probe loop stops scheduling new requests and drains requests already in progress.
Draining is outside the measured phase elapsed time.

The benchmark verifies all normal commits, both the native checkpoint and native model during
the outage, every failed attempt's source and checkpoint, loss of the stale-owner write, and
the exact repair's committed receipt and unique durable attempt IDs. It measures application
dependency failure and recovery through the real broker. Network interruption, provider failover,
process restart and reactors are outside this fixture. Probe and counter overhead and broker
resource contention both contribute to the elapsed numbers. The results cannot establish which
part of the broker spent time without further profiling.

## Compare revisions

Use the same benchmark source at each candidate and baseline source revision. Build from separate
worktrees and preserve the exact harness patch hash for revisions that do not include the runner.
Archive the output directory, dependency manifest, and host/provisioning details from each run
using a different artifact filename. A stopped run may leave an `.incomplete` artifact with only
its finished rows.

Start with a repeated same revision comparison under an idle host. Before recording a comparison,
write down the host acceptance criteria and an acceptable regression margin for elapsed recovery,
commit throughput and tail latency. Run an equal number of independent baseline-first and
candidate-first pairs. Treat each process run as one independent observation. Take paired ratios
or differences per row and phase, and report intervals across pairs. Preserve rejected and
incomplete runs separately. Use a focused provider or host profile before attributing a
difference to serialization, checkpoints or retry scheduling. The direct journal baseline is a
separate control for operation cost and its output is not comparable with the hosted timings.

## Measure journal operation cost

Use an isolated Fitz broker and run this command from the repository root. The matrix covers
single-document reads, fenced retry transitions, status loads, and recovery transitions across
independent workloads.

```sh
FITZ_TEST_ENDPOINT=ws://127.0.0.1:40939/ws \
  dotnet run -c Release --project bench/Portia.Benchmarks -- \
  --filter '*OperationalJournalBaselineBenchmarks*' --exporters json markdown
```

When BenchmarkDotNet cannot identify the local SDK, set `PORTIA_OPERATIONAL_BASELINE_DIRECT=1`
and run the project without filter arguments. Direct mode writes timed samples and provider
serialization sizes to `BenchmarkDotNet.Artifacts/results/`. Pass `PORTIA_BASELINE_COMMIT` and
`PORTIA_BASELINE_SDK` to record provenance. Compare only like-for-like scenarios with the same
runtime, broker, durability, workload count, and history size.

## Measure Accounts requests and projection catch-up

Dispatch the standalone `Accounts performance` workflow on the candidate branch with the `accounts_baseline` commit input.
Each native Linux Arm64 job builds both revisions with the candidate's benchmark source, pins
the provider image digests, and starts fresh providers for every independent process run. The app
and providers have separate CPU cores. A warmup and six same-build observations precede
six paired comparisons, with the two run orders used equally.
Download both `accounts-performance` artifacts, including incomplete runs if a process fails.

The workload starts the Accounts API and worker entry points. It sends demo-authenticated requests
through the HTTP pipeline and compares Fitz KV and PostgreSQL projections backed by Fitz events.
Each row records elapsed time, individual HTTP latencies and body bytes, process-wide managed
allocation and retained bytes after collection, provider call counts, and configured read-cache
operations. Fitz counts requests from the broker metrics listener. PostgreSQL counts commands from
Npgsql activities. The conditional row counts `200` responses that serialize a balance and empty
`304` responses. The backlog row records time from an acknowledged posting through the first
verified final balance for its account. Divide the backlog posting count by catch-up elapsed time
to report throughput. This interval includes worker startup and balance probes. Mixed traffic sends
reads and postings together, then probes verified visibility after the request burst.

For a local run, provide `FITZ_TEST_ENDPOINT`, `PORTIA_ACCOUNTS_FITZ_METRICS` with the broker's
`/metrics` URL, `PORTIA_ACCOUNTS_FITZ_IMAGE` with its digest, and `PORTIA_ACCOUNTS_REVISION`.
For PostgreSQL, also set `PORTIA_ACCOUNTS_POSTGRES` to the connection string and
`PORTIA_ACCOUNTS_POSTGRES_IMAGE` to the image digest. Use `Fitz` or `Postgres` as the provider.

```sh
dotnet run -c Release --project bench/Portia.Benchmarks -- accounts Fitz artifacts/accounts-fitz.json
```

Set `PORTIA_ACCOUNTS_SMOKE=1` for a smaller workload. Compare an individual read policy on the
same build by setting `PORTIA_ACCOUNTS_SHARE_READS=0` or `PORTIA_ACCOUNTS_CONDITIONAL=0` for its
control. Preserve the same cohort and durability settings for each pair. Review same-build p95
and p99 variation against the 5% and 10% control margins before interpreting paired differences.
