#!/usr/bin/env python3
"""Compare separate real-vector daemon replays on the same held-out inputs."""

from __future__ import annotations

import argparse
import json
import math
from dataclasses import dataclass
from pathlib import Path
from typing import cast

from dynamic_search import report_comparisons
from run import Json, object_from, parse, require


@dataclass(frozen=True)
class Replay:
    directory: Path
    result: Json
    case: Json
    ranks: list[list[int]]
    historical: bool = False


def load(spec: str, historical: bool = False) -> Replay:
    folder, separator, label = spec.rpartition(":")
    require(bool(separator and folder and label), f"Use DIRECTORY:CASE: {spec}")
    path = Path(folder).resolve(strict=True)
    result = parse((path / "results.json").read_bytes())
    case = object_from(object_from(result["cases"])[label])
    ranks = cast(list[list[int]], parse((path / "ranked_file_ids.json").read_bytes())[label])
    return Replay(path, result, case, ranks, historical)


def assert_matched(reference: Replay, other: Replay) -> None:
    for key in ("dataset_sha256", "vectors", "files", "dimensions"):
        require(other.result[key] == reference.result[key], f"{other.directory}: different {key}")
    expected, actual = object_from(reference.result["settings"]), object_from(other.result["settings"])
    keys = (
        "queries",
        "warmup",
        "chunks_per_file",
        "seed",
        "size",
        "top_k",
        "concurrency",
        "readers",
        "with_text",
        "edits",
        "edit_interval_ms",
        "document_delay_ms",
        "provider_port",
        "ranked_edits",
    )
    for key in keys:
        require(actual.get(key, False) == expected.get(key, False), f"{other.directory}: different {key}")
    if not other.historical:
        for key in ("publication_interval_ms", "post_drain_recall_queries"):
            require(actual.get(key, 0) == expected.get(key, 0), f"{other.directory}: different {key}")
    require(other.result["host"] == reference.result["host"], "Use replays with the same host and affinity count")


def latency(data: Json, name: str, percentile: str) -> float:
    return float(cast(float, object_from(data[name])[percentile]))


def phase(reference: Json, candidate: Json, latencies: str, throughput: str, target: float) -> Json:
    if not reference or not candidate:
        return {}
    ratios = {
        "p50": latency(reference, latencies, "p50") / latency(candidate, latencies, "p50"),
        "p95": latency(reference, latencies, "p95") / latency(candidate, latencies, "p95"),
        "throughput": float(cast(float, candidate[throughput])) / float(cast(float, reference[throughput])),
    }
    return {
        "reference": {"latency_ms": reference[latencies], "queries_per_second": reference[throughput]},
        "candidate": {"latency_ms": candidate[latencies], "queries_per_second": candidate[throughput]},
        "speedups": ratios,
        "targets_met": {key: value >= target for key, value in ratios.items()},
    }


def publication_summary(mixed: Json) -> Json:
    observer = object_from(mixed.get("publication_observer", {}))
    result = {key: value for key, value in observer.items() if not key.endswith("_windows")}
    reads = cast(list[Json], observer.get("request_windows", []))
    edits = cast(list[Json], observer.get("edit_windows", []))
    if not reads or not edits or any(item["committed_by_ms"] is None for item in edits):
        return result
    last_reply = max(cast(float, item["reply_ms"]) for item in reads)
    last_lower = max(last_reply, max(cast(float, item["committed_after_ms"]) for item in edits))
    last_upper = max(last_reply, max(cast(float, item["committed_by_ms"]) for item in edits))
    result["last_reply_ms"] = last_reply
    result["renames_by_last_reply"] = sum(cast(float, item["rename_finished_ms"]) <= last_reply for item in edits)
    result["known_commits_by_last_reply"] = sum(cast(float, item["committed_by_ms"]) <= last_reply for item in edits)
    result["all_replies_and_commits_ms_bounds"] = [last_lower, last_upper]
    result["queries_per_second_through_publication_bounds"] = [
        1000 * len(reads) / last_upper,
        1000 * len(reads) / last_lower,
    ]
    return result


def summarize(reference: Replay, replays: dict[str, Replay], target: float) -> Json:
    ranks = {label: item.ranks for label, item in replays.items()}
    cases = {label: item.case.copy() for label, item in replays.items()}
    options = argparse.Namespace(reference="exact", speedup_target=target, minimum_recall=None, minimum_p05_recall=None)
    comparisons = report_comparisons(cases, ranks, options)
    output: Json = {}
    for label, replay in replays.items():
        case = cases[label]
        mixed = object_from(case["mixed"])
        output[label] = {
            "directory": str(replay.directory),
            "instrumentation_control": "historical" if replay.historical else "matched",
            "read_only": phase(reference.case, case, "latency_ms", "responses_per_second", target),
            "mixed": phase(
                object_from(reference.case["mixed"]), mixed, "query_latency_ms", "responses_throughput", target
            ),
            "pareto": comparisons[label],
            "read_only_recall": {
                key: case[key] for key in ("mean_recall_vs_exact", "p05_recall_vs_exact", "underfilled")
            },
            "post_drain_recall": mixed.get("post_drain_recall", {}),
            "read_only_modes": case["modes"],
            "read_only_hnsw_efforts": case.get("reported_hnsw_efforts", {}),
            "mixed_modes": mixed.get("modes", {}),
            "mixed_storage_tiers": mixed.get("reported_storage_tiers", {}),
            "mixed_diagnostics": mixed.get("reported_diagnostics", {}),
            "publication": publication_summary(mixed),
        }
    return {
        "target": target,
        "dataset": reference.result["dataset"],
        "dataset_sha256": reference.result["dataset_sha256"],
        "vectors": reference.result["vectors"],
        "observations": output,
    }


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--reference", required=True, metavar="DIRECTORY:CASE")
    parser.add_argument("--case", default=[], action="append", metavar="LABEL=DIRECTORY:CASE")
    parser.add_argument("--historical", default=[], action="append", metavar="LABEL=DIRECTORY:CASE")
    parser.add_argument("--target", type=float, default=40)
    parser.add_argument("--output", type=Path)
    args = parser.parse_args()
    require(math.isfinite(args.target) and args.target > 0, "Target must be positive and finite")
    reference = load(args.reference)
    require(reference.case["configured_algorithm"] == "exact", "Use an explicitly exact denominator")
    observations = {"exact": reference}
    for entries, historical in ((args.case, False), (args.historical, True)):
        for spec in entries:
            label, separator, path = spec.partition("=")
            require(bool(separator and label and label not in observations), "Use distinct LABEL=DIRECTORY:CASE values")
            replay = load(path, historical)
            assert_matched(reference, replay)
            observations[label] = replay
    require(len(observations) > 1, "Supply at least one candidate comparison")
    result = json.dumps(summarize(reference, observations, args.target), indent=2) + "\n"
    if args.output is not None:
        args.output.write_text(result, encoding="utf-8")
    print(result, end="")


if __name__ == "__main__":
    main()
