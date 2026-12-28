# Compiler benchmarks

This executable verifies and measures the current Portia compiler tooling. It implements the first
measurement slice of the [benchmark design](../../docs/compiler-benchmarks.md). Timing reports are
diagnostic comparisons; they do not establish the complete qualification requested by issue #175.

Build and verify from the repository root:

```sh
dotnet build bench/Portia.Compiler.Benchmarks --configuration Release
dotnet bench/Portia.Compiler.Benchmarks/bin/Release/net11.0/Portia.Compiler.Benchmarks.dll list
dotnet bench/Portia.Compiler.Benchmarks/bin/Release/net11.0/Portia.Compiler.Benchmarks.dll verify --size small
```

Verification covers eight Portia generators, seven diagnostic analyzers, two suppressors and one code-fix provider.
The manifest includes representative application requests, generator edits and isolated generators, analyzer compilation
and document requests, nine code-fix actions with six stages each, and eight project Fix All cases.
The newer contract metadata path has a description edit and a `PORTIA031` activation control.
The representative graph uses valid Common/Core/Api/Worker projects, compilation references, correct
project convention options and no diagnostic controls. Its body/metadata/member edits include
generation and changed-document syntax/semantic diagnostics; full graph diagnostics and consumer
emission are checked after timing. `applications/all/full` measures generation plus full graph
diagnostics; `applications/all/analyze` starts from generated input.
`applications/all/irrelevant-reference` adds a deterministic assembly with no Portia contracts to
Core and checks that generated output remains identical across the whole graph.
Generator verification checks clean/incremental output parity, compilation of combined consumers,
declared output-family changes, and stable tracked model steps. Code fixes use actual diagnostics,
map portable locations to workspace trees, apply real operations and compile all affected projects.
They must remove every targeted diagnostic. Small Fix All cases repair ten diagnostics; Standard
and Large repair 100. The namespace fixture scales references to 1, 10 and 100 respectively.

## Measure packed SDK builds

Pack the solution, then run the synthetic SDK workload from the repository root. It creates
an isolated solution and package cache under a new output directory. The small profile builds
Common, two Core layers, an adapter, shared Host setup, API, and Worker in packed CI. The large
profile builds 36 production projects with 37 features and 4,766 Core files. The source fixtures
include both grouped and individual request registration, event dispatch, and aggregate helper chains.
The body-only edit targets a handler in a group.
The `sparse` and `dense` profiles reproduce [#504](https://github.com/cntryl/portia/issues/504)
with one packed Core project, 240 features, and 16 helpers per feature. Each helper references its
predecessor once in `sparse` and 24 times in `dense`. The edit changes the body of the first helper.

```sh
dotnet pack Portia.slnx -c Release -o artifacts/packages
portia_version="$(dotnet msbuild src/Portia.Abstractions/Portia.Abstractions.csproj -getProperty:PackageVersion -nologo)"
dotnet bench/Portia.Compiler.Benchmarks/bin/Release/net11.0/Portia.Compiler.Benchmarks.dll sdk-build \
  --size large --samples 5 --package-version "$portia_version" --report-compiler-timings true \
  --output artifacts/compiler/sdk-large
```

The workload restores once and verifies the installed Portia package hashes against the local
feed. An untimed build checks that the packed structure analyzer reports PORTIA204 for an
unattached aggregate helper. The probe source is removed before sampling. Each sample measures
three Release builds with the same SDK settings. The clean build
compiles every project. The unchanged build skips Csc across the graph. The body-only edit
recompiles the edited handler and preserves the generated sources. The workload fails on
warnings, compile errors, unexpected compiler calls, or a change in generated output.

`sdk-build.json` records the dimensions, SDK and package identities, wall times, compiler calls,
and generated source hashes. The output directory also holds each build's binlog and console
log. `--report-compiler-timings true` runs a separate clean build with `ReportAnalyzer` enabled
and saves analyzer and generator elapsed times. Roslyn sums concurrent callback time, which can
include waits. Use sampled threads and the managed worker CPU counter when attributing analyzer work.

Use `sdk-qualify` to reproduce the original #504 dense clean-build target on a dedicated Linux Arm64
VM. Supply a writable, delegated cgroup v2 parent from the VM hierarchy with the CPU
controller enabled, no CPU quota on its ancestors, and `cgroup.kill` available. Each
clean build gets its own child cgroup so CPU accounting includes compiler subprocesses
after they exit. Run the benchmark controller in a sibling child of the delegated
parent and give it permission to migrate workers between the children.

```sh
PORTIA_COMPILER_HOST_POLICY=linux-arm64-vm \
  dotnet bench/Portia.Compiler.Benchmarks/bin/Release/net11.0/Portia.Compiler.Benchmarks.dll sdk-qualify \
  --baseline-packages artifacts/compiler/original-pack \
  --candidate-packages artifacts/compiler/candidate-pack --package-version 0.24.3 \
  --cgroup /sys/fs/cgroup/portia-benchmark --pairs 10 --seconds 1800 \
  --output artifacts/compiler/sdk-qualification
```

The candidate feed uses the same package versions as the original feed and substitutes only
`analyzers/dotnet/cs/Portia.Generators.dll` inside the analyzer archive. The command verifies
package identity, the ownership probe, and incremental output on both sides before timing.
It measures A/A first, then alternates A/B order across clean builds on the same host.
Exit 0 means the paired confidence interval establishes at least 15% lower median clean-build
wall time. Exit 2 means the timing gate was inconclusive or missed its target. Exit 1
means collection, host acceptance, or verification failed. Retain the JSON summary,
JSONL observations, build logs and binlogs together.

Three analyzer cases exercise allocation growth. Use the existing `compare` command with
`analyzers/ComponentPracticeAnalyzer/reactors` to measure 50, 200,
500, or 1,000 unrelated reactors plus two more reactors for the same event.
`analyzers/ComponentPracticeAnalyzer/unrelated-types` checks the cost of analyzing declarations
outside Portia components, with 3,200 such declarations at `--size large`. At that size,
`analyzers/ApplicationBoundaryAnalyzer/repeated-calls` analyzes 25,600 assignments that call
source helpers. The repeated-call fixture also makes 256 calls from one query handler to the same
aggregate-hydrating helper. Verification checks the hydration warning at
each query call site.

`analyzers/ApplicationBoundaryAnalyzer/command-boundaries` measures opted-in full analysis with
50 to 1,000 command handlers, shared helpers, alternate branches and unrelated calls. Use the
`command-boundaries-handler-edit` and `command-boundaries-helper-edit` cases for compiler reuse
after changing one source document. All three use inputs whose findings are identical in the baseline
and candidate. `command-boundaries-findings` verifies all eight findings independently of timing.

Use `command-boundaries-conditional` to measure clean `CommitOnSuccess` handlers, including
mutually exclusive branches, a fallback after refusal, and a loop that exits on success.
`command-boundaries-conditional-findings` scales the number of warnings with the handler count.
Half of the handlers have a guarded pair (`PORTIA224`) and half can repeat a successful save
(`PORTIA225`). Compare this case only between revisions that report both warnings. The evidence
hash includes the two call sites for each pair. Run A/A calibration first and apply the
[performance budgets](../../docs/compiler-benchmarks.md#comparisons-and-decision-rules).

The `analyzers/<component>/active` and `analyzers/<component>/irrelevant` cases share Common and Core
inputs. `all` runs the suite concurrently and `compiler` collects compiler diagnostics on the same
inputs. The suppression cases use deterministic CA1716, IL2026 and IL3050 producers with positive
and negative controls. `keyword-producer` and `trim-producer` measure the producers alone. The
evidence hash includes diagnostic locations, properties and suppression state.

Compare ownership publication with
`analyzers/ApplicationStructureAnalyzer/ownership-wide` and
`analyzers/ApplicationStructureAnalyzer/ownership-hot`. These cases run the same helper chains
with different feature layouts. The first gives each chain its own feature. The second puts
all chains in one feature and exercises concurrent requests for its ownership snapshot.
Use a comma-separated `--case` list to collect both under the same host preflight.

Measure routine edits with `applications/all/body` and `applications/all/helper`. Both start
from a populated driver and include generation and changed-document diagnostics. The matching
`compiler` cases keep the generators and compiler diagnostics. The `analyzer` cases prepare the
edited generated compilation before timing changed-document analyzer diagnostics. Compare the same
case between revisions. The phase and complete request have different timed boundaries.

Run A/A calibration using the same immutable executable on the macOS reference host:

```sh
dotnet bench/Portia.Compiler.Benchmarks/bin/Release/net11.0/Portia.Compiler.Benchmarks.dll host
dotnet bench/Portia.Compiler.Benchmarks/bin/Release/net11.0/Portia.Compiler.Benchmarks.dll calibrate \
  --case generators/all/body --size small --pairs 10 --samples 10 --warmup 3 --seconds 300 \
  --output artifacts/compiler/calibration
```

Calibration requires matching compiler tooling on both sides, at least ten process pairs and
100 operations per side. Both confidence bounds
must lie within the declared positive/negative margin for median, P95 and allocations. An apparent
speedup from drift also fails A/A. Warmup uses independent compilations of the measured size. A
calibration verdict applies to its case, dimensions and recorded host; it does not qualify the full
compiler matrix. Exit 2 means collection completed but calibration was inconclusive; exit 1 means
collection or host acceptance failed.

The controller requires a ten-second idle preflight and a one-second quiet interval before each
worker. It samples host CPU/memory/thermal/power state while each managed worker runs, subtracting
worker and controller CPU from observed host activity. Background CPU over 10%, increased swap,
memory/thermal pressure, low-power mode or unavailable required telemetry stop collection. Rejected
observations and already completed samples remain in the raw log. For a Linux Arm64 VM,
set `PORTIA_COMPILER_HOST_POLICY=linux-arm64-vm` to use the explicitly recorded
`linux-arm64-vm-1` policy. Guest thermal telemetry is unavailable. CPU, memory, swap,
and throttling checks still apply. A short worker exit tail is included in the preceding
accepted counter interval rather than evaluated on its own. Keep evidence and verdicts
separate from the macOS reference host. SDK subprocess workloads need separate process-tree
accounting. The strict timing policy currently covers managed Roslyn workers.

Run a bounded diagnostic A/A comparison using two processes per pair:

```sh
dotnet bench/Portia.Compiler.Benchmarks/bin/Release/net11.0/Portia.Compiler.Benchmarks.dll run \
  --case generators/all/body --size small --pairs 5 --samples 10 --seconds 300 \
  --output artifacts/compiler/aa
```

Each operation gets fresh compilation/driver/workspace state. Edit cases start from a populated
baseline generator driver. Compiler metadata references are reused within a worker. Code-fix
discovery starts after the diagnostic has bound the project, as it does when a real diagnostic
drives a light bulb; `discover-cached` intentionally primes the same-project context lookup.
`cold` means creating a new driver in a warm worker. It is not process or machine cold start.
`complete` measures discovery, preview, change computation, workspace application and diagnostic
refresh, starting from an already available diagnostic. Other stages refresh and compile after
their timers. Consumer emit validation, hashing, serialization and tracing stay outside isolated
timers; Roslyn binding needed to perform the measured operation remains included.

For A/B, publish each revision's harness to a separate immutable directory. Both must contain the
same harness bytes and fixture protocol and use the same SDK/runtime/Roslyn. Publish the harness once,
copy that directory for the candidate, and replace only the generator/analyzer/code-fix DLLs being
compared. Changing harness code or fixtures requires a new baseline and A/A calibration. Freeze application/framework
references from the baseline so rebuilding unrelated assemblies cannot change compiler input:

```sh
dotnet artifacts/compiler/baseline/Portia.Compiler.Benchmarks.dll references \
  --output artifacts/compiler/references.json
export PORTIA_COMPILER_REFERENCES="$PWD/artifacts/compiler/references.json"
dotnet artifacts/compiler/candidate/Portia.Compiler.Benchmarks.dll compare \
  --baseline artifacts/compiler/baseline/Portia.Compiler.Benchmarks.dll \
  --candidate artifacts/compiler/candidate/Portia.Compiler.Benchmarks.dll \
  --case generators/all/body --size standard --pairs 10 --samples 20 --seconds 1800 \
  --output artifacts/compiler/comparison
```

The default JSON generator comes from the explicitly pinned .NET 11.0.1 reference pack alongside
the runtime installation. Set `PORTIA_JSON_GENERATOR` to an explicit DLL path for another approved
reference pack. Every worker records its actual hash, Roslyn/runtime/OS/architecture, component
DLL hashes, a fingerprint of the harness IL, reference hash and fixture hash. Mismatched inputs, unequal outputs and
incomplete
pairs cannot produce a compatible comparison. Intentionally changed generated output needs review
and a new comparison contract; the current protocol requires identical output hashes across revisions.
The current report protocol is `portia-compiler-benchmarks-5`; prior reports are rejected.

Use the same size and worker settings for `generators/all/cold` and `generators/portia-only/cold`,
or for the matching `body` cases, to inspect the effect of running the pinned System.Text.Json
generator alongside Portia. The `portia-only` timer covers all eight Portia generators. Its
verification then enables System.Text.Json, emits the consumer and checks every Portia output
for identical content. The two modes produce different output sets, so collect separate reports
and compare only like modes across revisions.
Workers also record the warm-up count and fixture size, and comparisons reject different warm-up
configurations.

Raw JSONL uses a new filename per invocation. Completed samples are flushed while the child runs;
timeouts and nonzero worker exits produce an incomplete summary and exit 1. The controller alternates
AB/BA order, runs workers sequentially, and enforces the total time budget. Median comparisons use
process-pair bootstrap intervals and the proposed percentage/absolute margins. Fewer than five
pairs are explicitly insufficient. Process lifetime includes verification and setup; it is not an
operation latency. Per-sample latency, CPU, process allocation and GC counts have their own fields.
A complete diagnostic comparison exits 0 even when a metric reports regression or inconclusive;
that exit code confirms collection and verification, not performance acceptance.

To reproduce the original controlled measurements for [#504](https://github.com/cntryl/portia/issues/504),
compare with `e115b041` (0.24.3) and use `c7cf997c` (0.24.5) for component regression checks. Use the same harness,
reference manifest and SDK for both. Calibrate each Standard case on the measurement host first.
Run ten A/B process pairs with twenty operations per worker. Use `ownership-wide` for dense
structure CPU and `ownership-hot` to check contention when the helpers share one feature. Run
`applications/{all,analyzer,compiler}/{body,helper}` and the active and irrelevant cases for all
seven diagnostic analyzers and both suppressors. Use the per-component intervals and margins
for regression decisions. Run the 1,000-edit retention probe for the candidate and compiler control.

The managed summary's `analyzerTargetRatios` use a candidate-to-baseline ratio and a 95% interval
resampled by process pair. The dense median CPU and helper analyzer P95 targets are 0.50 and 0.75.
Check the complete Standard body-edit P95 against 100 ms. If the matched compiler and generator
control exceeds 100 ms, check the analyzer-phase P95 against 20 ms and use the complete body-edit
ratio to confirm improvement. These measurements require a matching accepted calibration.

The accepted local #504 release check uses the packed Accounts solution. It requires at least 5%
lower clean-build wall time and 10% lower wall time after a Core body edit, measured as the median
of paired changes. The median paired build-tree CPU increase may be at most 5% for either workload. Keep the Accounts
sources, SDK, runtime packages, and build settings fixed. Swap only `Portia.Generators.dll` between
the original 0.24.3 analyzer and the candidate, and require the same diagnostics and generated
sources. The local decision accepts five balanced pairs without mandatory host calibration or
confidence intervals. The dense and Standard cases remain available for performance diagnosis.

Capture the real Accounts compiler inputs once, then reuse that immutable snapshot for both revisions:

```sh
dotnet bench/Portia.Compiler.Benchmarks/bin/Release/net11.0/Portia.Compiler.Benchmarks.dll capture-accounts \
  --root . --output artifacts/compiler/accounts-input
export PORTIA_COMPILER_ACCOUNTS="$PWD/artifacts/compiler/accounts-input"
dotnet bench/Portia.Compiler.Benchmarks/bin/Release/net11.0/Portia.Compiler.Benchmarks.dll verify --corpus accounts
```

Capture builds Common, Core, Host, Api, Mcp, and Worker, obtains their SDK compiler arguments and freezes sources,
additional files, analyzer configuration, references, external generators and adjacent dependencies.
It requires access to the repository's configured package sources. Replay substitutes the Portia
generator assemblies under test. Every captured DLL must match its manifest hash; missing registry
entries and escaping paths are rejected. The eleven Accounts cases cover cold generation and populated
driver body edits, followed by clean-output parity and consumer emission. Use `--corpus accounts`
with other commands; its size is always `captured`. Capture revision and SDK are provenance; the
manifest hash identifies exact inputs, including uncommitted source captured at that revision.

`first-load` launches one request per fresh worker with no warmup. Its parent-observed
`FirstRequestMilliseconds` includes launch, runtime/harness initialization, fixture preparation,
execution and notification transport. The child waits for the parent's acknowledgement before
starting consumer verification. The sample separately
records preparation and verification durations. This is process cold with warm filesystem/OS caches,
not machine cold. Median needs five pairs; cold P95 needs 100 independent launches per side.

```sh
dotnet bench/Portia.Compiler.Benchmarks/bin/Release/net11.0/Portia.Compiler.Benchmarks.dll first-load \
  --case applications/all/full --size small --pairs 5 --seconds 300 \
  --output artifacts/compiler/first-load
dotnet bench/Portia.Compiler.Benchmarks/bin/Release/net11.0/Portia.Compiler.Benchmarks.dll retention \
  --size standard --edits 1000 --output artifacts/compiler/retention.json
dotnet bench/Portia.Compiler.Benchmarks/bin/Release/net11.0/Portia.Compiler.Benchmarks.dll retention \
  --size standard --edits 1000 --component compiler --output artifacts/compiler/retention-compiler.json
dotnet bench/Portia.Compiler.Benchmarks/bin/Release/net11.0/Portia.Compiler.Benchmarks.dll cancellation \
  --case applications/all/full --size small --samples 10 --delay-ms 1 \
  --output artifacts/compiler/cancellation.json
```

Retention keeps one evolving four-project graph and weak references to retired Core compilations,
with full collections outside request timers at 0/100/500/1000 edits. The compiler control uses the
same inputs and generators with compiler diagnostics only. The memory check
allows post-100 managed growth of max(10%, 8 MiB) and at most two retired outputs alive. Shorter runs
are smoke checks, never retention qualification. Interrupted sessions preserve their checkpoints.
This probe does not yet cover workspace/code-fix cache retention.

Canceled non-mutating code-fix requests retry on the same workspace and compare exact verified output
against an independent uninterrupted control. The retry and control run outside the cancellation response
timer. A request that completes before or during cancellation does not count as retry evidence.

Cancellation is requested after entry to the public benchmark request, with a five-second watchdog;
it does not establish entry into a particular generator callback. Reports distinguish requests that
finished before cancellation, canceled requests and requests that completed after cancellation.
Only computation/discovery/preview code-fix stages are eligible; workspace publication is a separate
boundary. Each settled code-fix trial checks that the workspace still holds its original solution.
A changed solution fails the trial. A watchdog timeout leaves the workspace check unavailable.
Both reports include tooling/fixture identities. Retention records host counters; neither
probe enforces the campaign's host
policy. Their latencies remain diagnostic until the operator supplies a controlled host. Correctness
tests and short probes can run while timing campaigns are deferred.

The harness rejects reuse of an independently prepared operation. Its tests also reject missing
components/actions, stale/overbroad output changes and nonfinite comparisons, and verify allocations
made on asynchronous worker threads. Ordinary CI runs correctness verification, not timing gates.

The remaining design work includes more reference and metadata variations,
code-fix cache retention and callback-level cancellation,
profiling orchestration, and controlled qualification of the new session/first-load/editor paths. Analyzer workloads currently include explicit
diagnostic controls and generated/prebound input; their totals are not a clean application's IDE
latency. Until those remaining paths are implemented, use these results to investigate
individual operations; the broader qualification remains incomplete.
