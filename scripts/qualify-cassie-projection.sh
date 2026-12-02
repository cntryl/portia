#!/usr/bin/env bash
set -euo pipefail

image='ghcr.io/cntryl/cassie@sha256:b1c45d2d5d24f8362281f8880f4f20756ccd66debe5117973bf5c90e0f6b8eb9'
probe="${1:?Pass the published qualification probe directory}"
output="${2:?Pass the evidence output directory}"
mkdir -p "$output"
current=''

cleanup() {
  if [[ -n "$current" ]]; then
    docker stop "$current" >/dev/null 2>&1 || true
  fi
}
trap cleanup EXIT

{
  date -u '+%Y-%m-%dT%H:%M:%SZ'
  git rev-parse HEAD
  git status --short
  uname -a
  lscpu
  dotnet --info
  df -T "$output"
  docker info --format '{{.OSType}} {{.Architecture}} {{.Driver}} {{.KernelVersion}}'
  docker image inspect "$image" --format '{{json .RepoDigests}} {{.Architecture}} {{index .Config.Labels "org.opencontainers.image.revision"}}'
  sha256sum "$probe/Portia.CassieQualification.dll" "$probe/Portia.Cassie.dll"
} > "$output/environment.txt"

run_case() {
  local storage="$1" policy="$2" shape="$3" label="$4" instrument="$5" sample_count="$6"
  current="portia-qual-${label}-$$"
  docker run --rm -d --name "$current" -p 127.0.0.1::5432 \
    -e "CASSIE_STORAGE_MODE=$storage" -e CASSIE_STORAGE_PATH=/data/cassie \
    -e CASSIE_ROOT_PASSWORD=qualification-only -e CASSIE_ALLOW_INSECURE_NON_LOOPBACK_LISTEN=1 \
    "$image" >/dev/null
  local binding port
  binding="$(docker port "$current" 5432/tcp)"
  port="${binding##*:}"

  local ready='no'
  for _ in $(seq 1 100); do
    if (echo > "/dev/tcp/127.0.0.1/$port") 2>/dev/null; then
      ready='yes'
      break
    fi
    sleep 0.1
  done

  if [[ "$ready" != 'yes' ]]; then
    docker logs "$current" > "$output/$label-server.log" 2>&1 || true
    echo "Cassie did not open its port for $label" >&2
    return 1
  fi

  { uptime; ps -eo pid,pcpu,comm --sort=-pcpu | sed -n '1,12p'; } > "$output/$label-load-before.txt"
  CASSIE_TEST_CONNECTION_STRING="Host=127.0.0.1;Port=$port;Username=root;Password=qualification-only;Database=postgres;SSL Mode=Disable" \
    CASSIE_QUAL_STORAGE="$storage" CASSIE_QUAL_IMAGE="$image" CASSIE_QUAL_RUN="$label" \
    CASSIE_QUAL_POLICY="$policy" CASSIE_QUAL_CHECKPOINT="$shape" CASSIE_QUAL_INSTRUMENT="$instrument" \
    CASSIE_QUAL_SAMPLES="$sample_count" CASSIE_QUAL_WARMUPS=20 \
    dotnet "$probe/Portia.CassieQualification.dll" > "$output/$label.json" 2> "$output/$label.stderr"
  { uptime; ps -eo pid,pcpu,comm --sort=-pcpu | sed -n '1,12p'; } > "$output/$label-load-after.txt"
  docker stop "$current" >/dev/null
  current=''
}

for storage in memory local; do
  run_case "$storage" strict existing "$storage-aa1" no 100
  run_case "$storage" strict existing "$storage-aa2" no 100

  for policy in default strict replayable; do
    for shape in first existing; do
      run_case "$storage" "$policy" "$shape" "$storage-$policy-$shape" no 100
    done
  done

  run_case "$storage" strict existing "$storage-aa3" no 100
done

for policy in default strict replayable; do
  for shape in first existing; do
    run_case memory "$policy" "$shape" "activities-$policy-$shape" yes 10
  done
done

python3 - "$output" <<'PY'
import json
import pathlib
import sys

root = pathlib.Path(sys.argv[1])
summary = {}
passed = True
for storage in ("memory", "local"):
    data = [json.loads((root / f"{storage}-aa{index}.json").read_text()) for index in (1, 2, 3)]
    values = {}
    for metric in ("medianMilliseconds", "p95Milliseconds"):
        samples = [item[metric] for item in data]
        spread = max(samples) / min(samples) - 1
        values[metric] = {"values": samples, "relativeSpread": spread}
        passed &= spread <= 0.10
    summary[storage] = values
summary["calibrated"] = passed
summary["maximumRelativeSpread"] = 0.10
(root / "calibration.json").write_text(json.dumps(summary, indent=2) + "\n")
print(json.dumps(summary, indent=2))
if not passed:
    raise SystemExit("A/A calibration exceeded the 10% spread limit; do not claim a speedup.")
PY
