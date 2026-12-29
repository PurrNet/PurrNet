#!/usr/bin/env bash
# Regression checks for the scaling summary, independent of Unity.
set -euo pipefail
script="${1:-$(dirname "$0")/bench-scaling.sh}"
root="$(mktemp -d)"
trap 'rm -rf "$root"' EXIT
mkdir -p "$root/partial" "$root/complete" "$root/single" "$root/empty"
cat > "$root/partial/size-10-server.json" <<'JSON'
{"connections":10,"serverScenarios":{"StateReplication":{"serverCpuPercent":12.1,"onWireSentBytesPerSec":10240}}}
JSON
cat > "$root/partial/size-25-clients.json" <<'JSON'
{"connections":25,"clientScenarios":{"StateReplication":[{"rttP95Ms":7.2,"receivedBytesPerSec":5120}]}}
JSON
cat > "$root/partial/size-50-server.json" <<'JSON'
{"connections":50,"serverScenarios":{"StateReplication":{"serverCpuPercent":0,"onWireSentBytesPerSec":20480}}}
JSON
cat > "$root/partial/size-50-clients.json" <<'JSON'
{"connections":50,"clientScenarios":{"StateReplication":[{"rttP95Ms":0,"receivedBytesPerSec":5120}]}}
JSON
render() { GITHUB_STEP_SUMMARY="$root/$1.md" bash "$script" "$root/$1" 15 10; }
assert() { grep -Fq -- "$2" "$root/$1.md" || { echo "FAIL $1: expected $2" >&2; exit 1; }; }
reject() { if grep -Fq -- "$2" "$root/$1.md"; then echo "FAIL $1: unexpected $2" >&2; exit 1; fi; }
render partial
assert partial 'x-axis [10, 50]'
assert partial 'line [12.1, 0]'
assert partial 'line [10, 20]'
assert partial 'x-axis [25, 50]'
assert partial 'line [7.2, 0]'
assert partial 'CPU % vs connections — StateReplication: missing measurements at 25 connections.'
assert partial 'RTT p95 (ms) vs connections — StateReplication: missing measurements at 10 connections.'
reject partial 'line [12.1, 0, 0]'
reject partial 'line [0, 7.2, 0]'
echo 'PASS partial inputs retain true zeros but omit missing samples'
cp "$root/partial/size-50-server.json" "$root/complete/size-50-server.json"
cp "$root/partial/size-50-clients.json" "$root/complete/size-50-clients.json"
cp "$root/partial/size-10-server.json" "$root/complete/size-10-server.json"
cat > "$root/complete/size-10-clients.json" <<'JSON'
{"connections":10,"clientScenarios":{"StateReplication":[{"rttP95Ms":8,"receivedBytesPerSec":5120}]}}
JSON
render complete
assert complete 'line [12.1, 0]'
assert complete 'line [8, 0]'
assert complete 'line [10, 20]'
reject complete 'missing measurements at'
echo 'PASS complete input retains every measured sample'
cp "$root/partial/size-10-server.json" "$root/single/size-10-server.json"
cp "$root/partial/size-25-clients.json" "$root/single/size-25-clients.json"
render single
assert single 'CPU % vs connections — StateReplication: not enough measured connection sizes.'
assert single 'RTT p95 (ms) vs connections — StateReplication: not enough measured connection sizes.'
assert single 'Server downstream KB/s vs connections — StateReplication: not enough measured connection sizes.'
reject single 'xychart-beta'
echo 'PASS single measurement does not invent a trend'
render empty
assert empty 'No datapoints collected.'
reject empty 'xychart-beta'
echo 'PASS empty artifact directory'
