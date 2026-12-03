# Cassie projection qualification

This record separates functional recovery, physical sync observation, and timing. It does not
claim a suite-speed improvement or production performance acceptance.

## Conflict/no-op sync trace

On 2026-12-02, an isolated local-storage Cassie server ran from image index
`sha256:b1c45d2d5d24f8362281f8880f4f20756ccd66debe5117973bf5c90e0f6b8eb9`, whose source revision is
`1d90dab163044604096b5bee728e11c3a247e375`. The server ran on Docker Desktop's Linux arm64 VM,
kernel `7.0.14-linuxkit`, with overlayfs storage. A separate privileged diagnostic container attached
strace 6.1 to the server process and all its threads, recording `fsync`, `fdatasync`, and `syncfs`
with realtime timestamps and file paths. This was an instrumented diagnostic, not a latency run.

After inserting the existing row and waiting two seconds, the real Cassie .NET client issued 50
parameterized autocommit inserts with Portia's checkpoint columns and
`ON CONFLICT (identity) DO NOTHING`. All reported zero affected rows. The trace contains **zero**
observed sync syscalls while those statements ran and no WAL or ledger syncs during their subsequent
two-second drain. Five syncs in the drain concerned the leadership lock and directory. The same client
then issued 50 successful new-row checkpoint-shaped inserts; the tracer recorded 600 `fsync` calls
during that control window, including 300 on the WAL and 300 on its ledger. These are process-wide
observations, not per-statement attribution. The [client windows](evidence/cassie-policy-2026-12-02/noop-windows.json)
and [raw syscall trace](evidence/cassie-policy-2026-12-02/noop-syscalls.txt) are retained.
Run `python3 scripts/summarize-cassie-sync-trace.py` with those two paths to reproduce the window
counts. An unresolved file descriptor is counted separately, not discarded.

The exact Cassie source has an [empty staged-write path](https://github.com/cntryl/cassie/blob/1d90dab163044604096b5bee728e11c3a247e375/crates/cassie-engine/src/app/statement_mutation.rs#L150-L169)
that avoids a data commit when no writes or changed storage overlay remain. The observation is
consistent with that path; it does not prove which internal branch each statement took, rule out
work delayed beyond the drain, or establish behavior for other versions, concurrent conflicts, or
storage configurations. In particular, no per-operation sync count is inferred from a SQL command
or a generic storage-write counter.

## Replay after projection loss

`ShouldRebuildReplayableProjectionGivenRetainedEventsAfterLoss` uses real Fitz and Cassie services.
It projects retained events with the explicit replayable policy, removes the original projection
tables, and rebuilds an empty projection from the same Fitz stream. It independently checks the
original and rebuilt row values and checkpoints, then verifies a second pass applies no increments.
This covers complete read-model loss and retained-source replay. It is not a crash, partial-loss,
unknown-commit, or cloud-durability qualification.

## Timing

`bench/Portia.CassieQualification` records raw batch latencies, the client activity observations,
the policy, checkpoint shape, seed row count, and final row/checkpoint verification. It must be run
against explicitly named memory and local servers built from the same image, with A/A calibration and
environment/load information. Activity spans are client observations, not physical commit or sync
counters. An initial instrumented memory/strict/existing-checkpoint A/A pair used 20 warmups and
100 samples per fresh table on the same server. Its medians were 48.82 and 44.73 ms; its p95s were
78.53 and 70.54 ms, an 11.3% p95 spread. The host load averages before the two runs were 92.64 and
109.95, with unrelated compile and test workloads active. The [raw A/A samples](evidence/cassie-policy-2026-12-02/)
are retained, but this pair fails the preselected 10% spread limit and cannot support a speedup claim.

The manually dispatched CI qualification job runs the uninstrumented matrix on a Linux arm64 runner,
starts a fresh Cassie server for each case, and saves all raw samples and environment information as
an artifact. It runs three matching A/A controls per storage profile and fails calibration if either
the median or p95 spread exceeds 10%. A separate instrumented pass captures client activity counts;
those measurements are not mixed into the latency samples.

The [2026-12-02 hosted run](https://github.com/cntryl/portia/actions/runs/46990342784) measured commit
`3cf63f4cda8cce81724d15c07b05195961774d17` on a four-vCPU Neoverse N2 runner using the same Cassie
image for every fresh server. The [raw results, environment, and per-case load observations](evidence/cassie-policy-2026-12-02/hosted-arm64-results.json)
are retained. Local-storage A/A spreads were 3.0% for the median and 3.1% for p95; memory A/A p95
spread was 18.3%, so the overall run failed calibration. Each matrix cell used a batch of one,
20 warmups, 100 measured batches, and 120 seeded rows. Every row and checkpoint was checked after
measurement. Local-storage medians ranged from 44.23 ms for replayable/existing to 60.54 ms for
strict/first in these individual cases. These are descriptive measurements, not a paired speedup
claim or a production latency estimate.

The separate ten-sample instrumented runs observed one SELECT and two UPDATE command activities per
existing-checkpoint batch. First-checkpoint batches observed two SELECTs, one INSERT, and two UPDATEs.
Strict and replayable each added one QUERY activity for their transaction-local declaration. BEGIN
and COMMIT are additional control requests and are not represented in those activity counts; the
counts are not packet or physical-sync measurements. The measured local-storage results and the
positive-control sync trace leave Cassie's commit and maintenance costs as a separate storage-engine
concern; Portia does not assume replayable work is safe for every application.
