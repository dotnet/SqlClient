#!/usr/bin/env python3
# Licensed to the .NET Foundation under one or more agreements.
# The .NET Foundation licenses this file to you under the MIT license.

"""Compare worst-observed async-health metrics."""

import argparse
from collections import Counter, defaultdict
import json
import math
from pathlib import Path
import re

DISPATCH_WARNING_THRESHOLD_MS = 1.0
DISPATCH_UNHEALTHY_THRESHOLD_MS = 10.0
STATUS_LABELS = {
    "healthy": "\U0001f7e2 Healthy",
    "warning": "\U0001f7e1 Warning",
    "unhealthy": "\U0001f534 Unhealthy",
    "unknown": "\u2754 Unknown",
}
METRICS = {
    "DispatchP99Ms": "Dispatch p99 (ms)",
    "ThreadPoolThreadsPeak": "Peak ThreadPool threads",
    "ProcessThreadsPeak": "Peak process threads",
}
PHASES = {"Startup", "ExtraIteration"}
CONFIG_FIELDS = {
    "UseConnectionPoolV2", "UseManagedSni", "UseOptimizedAsync", "Runtime", "OS",
    "ProcessorCount", "MinimumWorkerThreads", "MaximumWorkerThreads",
    "DiagnosticRunMode", "FirstBenchmarkInProcess", "ProcessId", "DriverVersion", "DriverSha256",
}
PROCESS_FIELDS = {"ProcessId", "DriverVersion", "DriverSha256"}
OUTCOME_FIELDS = (
    "Failed", "Cancelled", "OpenFailures", "Queued", "InFlight",
    "FirstWorkerOutcomesMissing", "ObservationsDropped",
)


def _configuration(data):
    """Match recorded workload/settings, allowing process IDs and driver identity to differ."""
    config = data.get("Configuration")
    if not isinstance(config, dict) or any(config.get(key) is None for key in CONFIG_FIELDS):
        raise ValueError(f"Missing BDN matching configuration: {data['CaseId']}")
    result = {key: value for key, value in config.items() if key not in PROCESS_FIELDS}
    for key in ("ConfiguredInvocationsPerIteration", "OperationsPerInvoke"):
        value = data.get(key)
        if type(value) is not int or value <= 0:
            raise ValueError(f"Invalid BDN workload configuration: {key}")
        result[key] = value
    return json.dumps(result, sort_keys=True, separators=(",", ":"))


def _origin(path):
    """Read side and optional repetition from either canonical or copied artifact layouts."""
    sides = [part for part in path.parts[:-1] if part in ("baseline", "current")]
    repetitions = {int(match[1]) for part in path.parts[:-1]
                   if (match := re.fullmatch(r"rep([1-9][0-9]*)", part))}
    if len(sides) != 1 or len(repetitions) > 1:
        raise ValueError(f"Ambiguous BDN artifact origin: {path}")
    return sides[0], next(iter(repetitions), None)


def _load(root):
    """Deduplicate aliases, rejecting conflicting contents or origin instead of choosing one."""
    if not root.is_dir():
        raise ValueError(f"Results directory does not exist: {root}")

    seen, owners = {}, {}
    for path in sorted(root.glob("**/async-health/*.json")):
        data = json.loads(path.read_text(encoding="utf-8-sig"))
        if data.get("SchemaVersion") not in (2, 3) or data.get("Kind") != "BenchmarkAsyncHealth":
            raise ValueError(f"Unknown BDN async-health schema: {path.name}")
        benchmark = data.get("Benchmark")
        if not isinstance(benchmark, str) or not benchmark:
            raise ValueError(f"Missing BDN benchmark identity: {path.name}")
        if (not isinstance(data.get("CaseId"), str) or not data["CaseId"] or
            not isinstance(data.get("Parameters"), str)):
            raise ValueError(f"Invalid BDN case identity: {path.name}")
        status = data["Status"]
        if status not in ("Completed", "Failed"):
            raise ValueError("Invalid BDN diagnostic status.")
        if (not isinstance(data.get("Summary"), (dict, type(None))) or
            not isinstance(data.get("Measurement"), (dict, type(None)))):
            raise ValueError("Invalid BDN measurement evidence.")
        if status == "Completed" and (not data.get("Summary") or not data.get("Measurement")):
            raise ValueError("Completed BDN diagnostic has no measurement evidence.")
        execution = data.get("Measurement") is None
        if data["Phase"] not in PHASES and not (execution and status == "Failed"):
            raise ValueError("Invalid BDN diagnostic phase.")
        signature = _configuration(data)
        relative = path.relative_to(root)
        side, repetition = _origin(relative)
        owner = (side, benchmark, data["Parameters"])
        if owners.setdefault(data["CaseId"], owner) != owner:
            raise ValueError(f"Conflicting BDN case origins: {data['CaseId']}")
        identity = (data["CaseId"], "execution" if execution else data["Phase"])
        if identity in seen:
            previous = seen[identity]
            if (previous["data"] != data or previous["side"] != side or
                (repetition is not None and previous["repetition"] is not None and
                 repetition != previous["repetition"])):
                raise ValueError(f"Conflicting BDN artifact aliases: {data['CaseId']}")
            if repetition is not None:
                previous["repetition"] = repetition
        else:
            seen[identity] = dict(data=data, side=side, repetition=repetition,
                                  configuration=signature)
    return list(seen.values())


def _number(value):
    if value is not None and (type(value) not in (int, float) or
                              not math.isfinite(value) or value < 0):
        raise ValueError(f"Invalid nonnegative BDN metric: {value!r}")
    return value


def _reduce(records):
    """Take independent metric maxima and preserve failures for the report exit status."""
    data = [record["data"] for record in records]
    summaries = [item.get("Summary") or {} for item in data]
    drivers = {(item["Configuration"]["DriverVersion"], item["Configuration"]["DriverSha256"])
               for item in data}
    if len(drivers) != 1:
        raise ValueError("Multiple driver identities in one BDN side/configuration.")
    metrics = {}
    for metric in METRICS:
        values = [_number(summary.get(metric)) for summary in summaries]
        metrics[metric] = max((v for v in values if v is not None), default=None)

    # Keep validating raw diagnostics even though the table displays only three metrics.
    for item, summary in zip(data, summaries):
        _number(summary.get("FirstWorkerQueueP99Ms"))
        measurement = item.get("Measurement")
        if measurement is None:
            continue
        _number(summary.get("Samples"))
        _number(summary.get("Missing"))
        if measurement.get("ObserverError") is None:
            _number(measurement.get("ResourceSamplesDropped"))
        operations = item.get("Operations") or {}
        for field in OUTCOME_FIELDS:
            _number(operations.get(field))
    return dict(metrics=metrics, failed=any(item["Status"] == "Failed" for item in data))


def build_comparison(root):
    """Pair only compatible settings; percentages compare maxima, never pooled sample percentiles."""
    groups = defaultdict(lambda: defaultdict(list))
    for record in _load(Path(root)):
        data = record["data"]
        key = (data["Benchmark"], data["Parameters"], record["configuration"])
        groups[key][record["side"]].append(record)

    entries = []
    for (benchmark, parameters, signature), sides in sorted(groups.items()):
        baseline = _reduce(sides["baseline"]) if "baseline" in sides else None
        current = _reduce(sides["current"]) if "current" in sides else None
        metrics = {}
        for metric in METRICS:
            before = baseline["metrics"][metric] if baseline else None
            after = current["metrics"][metric] if current else None
            delta = after - before if before is not None and after is not None else None
            metrics[metric] = dict(
                baseline=before, current=after, delta=delta,
                deltaPct=delta / before * 100 if delta is not None and before else None)
        dispatch = metrics["DispatchP99Ms"]["current"]
        if dispatch is None:
            status = "unknown"
        elif dispatch > DISPATCH_UNHEALTHY_THRESHOLD_MS:
            status = "unhealthy"
        elif dispatch >= DISPATCH_WARNING_THRESHOLD_MS:
            status = "warning"
        else:
            status = "healthy"
        entries.append(dict(benchmark=benchmark, parameters=parameters,
                            metrics=metrics, status=status, key=(benchmark, parameters, signature),
                            failed=any(side["failed"] for side in (baseline, current) if side)))
    entries.sort(key=lambda e: (e["metrics"]["DispatchP99Ms"]["deltaPct"] is None,
                               -(e["metrics"]["DispatchP99Ms"]["deltaPct"] or 0), e["key"]))
    return entries


def _text(value):
    return str(value).replace("|", "\\|").replace("\r", " ").replace("\n", " ")


def _value(value, metric, signed=False):
    if value is None:
        return "N/A"
    precision = 4 if metric.endswith("Ms") else 0
    return format(value, f"{'+' if signed else ''}.{precision}f")


def _cell(values, metric):
    pct = values["deltaPct"]
    percent = f"{pct:+.2f}%" if pct is not None else "N/A"
    return (f"{_value(values['current'], metric)} "
            f"({percent}; {_value(values['delta'], metric, signed=True)})")


def render(root, source_label=None):
    """Render the async-health table and its collapsible legend."""
    entries = build_comparison(root)
    lines = ["# Async health", ""]
    if source_label:
        lines.extend(["Source: " + _text(source_label), ""])
    if not entries:
        lines.append("No async-health artifacts were collected.")
        return "\n".join(lines) + "\n", False

    lines.extend([
        "| Status | Workload | " + " | ".join(METRICS.values()) + " |",
        "| --- | --- | ---: | ---: | ---: |",
    ])
    identities = Counter((e["benchmark"], e["parameters"]) for e in entries)
    for index, entry in enumerate(entries, 1):
        workload = ".".join(entry["benchmark"].rsplit(".", 2)[-2:])
        if entry["parameters"]:
            workload += f" {entry['parameters']}"
        if identities[(entry["benchmark"], entry["parameters"])] > 1:
            workload += f" (configuration {index})"
        values = [STATUS_LABELS[entry["status"]], workload]
        values.extend(_cell(entry["metrics"][metric], metric) for metric in METRICS)
        lines.append("| " + " | ".join(_text(value) for value in values) + " |")
    lines.extend([
        "", "<details>", "<summary>Legend</summary>", "",
        "- Only benchmarks from suites tagged with `[AsyncHealthDiagnoser]` appear in this report.",
        "- **Status** is based on current dispatch p99: "
        f"{STATUS_LABELS['healthy']} below {DISPATCH_WARNING_THRESHOLD_MS:g} ms \u00b7 "
        f"{STATUS_LABELS['warning']} from {DISPATCH_WARNING_THRESHOLD_MS:g} through "
        f"{DISPATCH_UNHEALTHY_THRESHOLD_MS:g} ms \u00b7 "
        f"{STATUS_LABELS['unhealthy']} above {DISPATCH_UNHEALTHY_THRESHOLD_MS:g} ms \u00b7 "
        f"{STATUS_LABELS['unknown']} when no value is available.",
        "- **Dispatch p99** measures how long a ThreadPool probe waits to run.",
        "- **Metric cells** show `current value (percent change; signed difference)` versus the "
        "baseline. Each metric uses its own maximum across measured windows. Deltas are N/A "
        "without a matching baseline; percent change is also N/A when the baseline is zero.",
        "", "</details>", "",
    ])
    return "\n".join(lines), any(entry["failed"] for entry in entries)


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--results-dir", type=Path, required=True)
    parser.add_argument("--out-md", type=Path,
                        help="Alternate output path; useful for preserving historical reports.")
    parser.add_argument("--source-label", help="Identify historical evidence in a regenerated report.")
    args = parser.parse_args(argv)
    markdown, failed = render(args.results_dir, args.source_label)
    output = args.out_md or args.results_dir / "benchmark-async-health-report-github.md"
    output.parent.mkdir(parents=True, exist_ok=True)
    output.write_text(markdown, encoding="utf-8")
    return 1 if failed else 0


if __name__ == "__main__":
    raise SystemExit(main())
