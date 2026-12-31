#!/usr/bin/env bash
# Run ReSharper InspectCode over the whole solution.
#
# Intended to run after `dotnet build`/`dotnet test`, so it uses --no-build by default.
# Writes artifacts/inspectcode/inspectcode.sarif and artifacts/inspectcode/inspectcode.txt.
# Exits non-zero only when ERROR-level findings are reported; warnings are report-only.
#
# Environment variables:
#   INSPECTCODE_SEVERITY  minimum severity to report [INFO, HINT, SUGGESTION, WARNING, ERROR]
#                         (default: HINT)
#   INSPECTCODE_OUTPUT    output directory (default: artifacts/inspectcode)
#   INSPECTCODE_BUILD=1   let InspectCode build the solution instead of using --no-build

set -euo pipefail

cd "$(dirname "${BASH_SOURCE[0]}")"

severity="${INSPECTCODE_SEVERITY:-HINT}"
out_dir="${INSPECTCODE_OUTPUT:-artifacts/inspectcode}"
sarif="$out_dir/inspectcode.sarif"
text="$out_dir/inspectcode.txt"

if ! command -v python3 >/dev/null 2>&1; then
    echo "inspect-code.sh requires python3 to summarize the SARIF report" >&2
    exit 2
fi

mkdir -p "$out_dir"

dotnet tool restore

build_args=(--no-build)
if [[ "${INSPECTCODE_BUILD:-0}" == "1" ]]; then
    build_args=()
fi

dotnet tool run jb inspectcode CsSsg.slnx \
    "${build_args[@]}" \
    --no-updates \
    --format=Sarif \
    --severity="$severity" \
    --output="$sarif" \
    --verbosity=ERROR

counts=$(python3 - "$sarif" "$text" "$severity" <<'PY'
import collections
import datetime
import json
import sys

sarif_path, text_path, severity = sys.argv[1], sys.argv[2], sys.argv[3]

with open(sarif_path, encoding="utf-8") as fh:
    report = json.load(fh)

results = [result for run in report.get("runs", []) for result in run.get("results", [])]


def location(result):
    locations = result.get("locations") or [{}]
    physical = locations[0].get("physicalLocation") or {}
    artifact = physical.get("artifactLocation") or {}
    region = physical.get("region") or {}
    return artifact.get("uri", ""), region.get("startLine", 0)


def level(result):
    return (result.get("level") or "warning").lower()


counts = collections.Counter(level(result) for result in results)
by_rule = collections.Counter(result.get("ruleId") or "<unknown>" for result in results)
ordered = sorted(results, key=lambda result: (*location(result), result.get("ruleId") or ""))

lines = [
    "# ReSharper InspectCode report",
    "",
    f"Generated: {datetime.datetime.now(datetime.timezone.utc).isoformat(timespec='seconds')}",
    "Solution: CsSsg.slnx",
    f"Minimum severity: {severity}",
    f"Findings: {len(results)}",
    "",
    "## By severity",
    "",
]
for name in ("error", "warning", "note"):
    lines.append(f"- {name}: {counts.get(name, 0)}")
lines.extend(["", "## By rule", ""])
for rule, count in by_rule.most_common():
    lines.append(f"- {count:4} {rule}")
lines.extend(["", "## Findings", ""])
for result in ordered:
    uri, start = location(result)
    rule = result.get("ruleId") or "<unknown>"
    message = result.get("message", {}).get("text", "")
    lines.append(f"{uri}:{start} [{level(result).upper()}] {rule}: {message}")

with open(text_path, "w", encoding="utf-8") as fh:
    fh.write("\n".join(lines) + "\n")

print(counts.get("error", 0), counts.get("warning", 0), len(results))
PY
)
read -r errors warnings total <<< "$counts"

echo "InspectCode: $total finding(s), $errors error(s), $warnings warning(s)"
echo "SARIF report: $sarif"
echo "Text report:  $text"

if (( errors > 0 )); then
    echo "InspectCode found $errors ERROR-level finding(s)." >&2
    exit 1
fi
