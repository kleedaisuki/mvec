#!/usr/bin/env python3
"""Measure a real, installed Debian kernel build tree without external services."""

from __future__ import annotations

import argparse
import hashlib
import json
import shutil
import sys
from contextlib import ExitStack
from functools import partial
from pathlib import Path
from tempfile import TemporaryDirectory
from typing import cast

from run import (
    ROOT,
    Json,
    LoopbackProvider,
    Options,
    Sample,
    Variant,
    compare,
    compare_footprints,
    host,
    mcp_client,
    measure,
    project,
    provider,
    require,
    shutdown_metrics,
    summarize,
)

SUFFIXES = frozenset({".h", ".c", ".S", ".lds", ".pl", ".py", ".sh", ".rs", ".mk", ".awk", ".cfg", ".yaml", ".yml"})
BUILD_NAMES = ("Kconfig", "Makefile", "Kbuild")
TOPICS = (
    "Where does task_struct define scheduling state and process relationships?",
    "How does the xarray API lock and store entries?",
    "Find the network device NAPI polling interface.",
    "Where are iov_iter and the generic scatter-gather helpers declared?",
    "Find the platform DMA coherent allocation helpers.",
    "Which definitions describe a Linux VFS file operation callback table?",
    "Where are sysfs attribute groups declared?",
    "Locate RCU list traversal and publication helpers.",
    "Where are the mm_struct virtual memory mappings represented?",
    "How does the DRM atomic modesetting helper API work?",
    "Find the clock framework's structures for registering a consumer.",
    "Where are foldable page table entries and their flags defined?",
    "Find the request structures and completion hooks for block multiqueue.",
    "Where are completion and wait queue interfaces declared?",
    "How does the compiler map read-once and write-once macros?",
    "Find timer queue linking and expiry definitions.",
)


def corpus_from(sources: list[Path], max_files: int | None) -> tuple[dict[str, bytes], Json]:
    files: dict[str, bytes] = {}
    packages: dict[str, Json] = {}
    manifest = hashlib.sha256()
    for source in sources:
        name = source.name
        require(source.is_dir() and name not in packages, f"Missing or duplicate source root: {source}")
        selected = 0
        total = 0
        for path in sorted(source.rglob("*")):
            if max_files is not None and len(files) >= max_files:
                break
            if (path.suffix not in SUFFIXES and not path.name.startswith(BUILD_NAMES)) or path.is_symlink() or not path.is_file():
                continue
            data = path.read_bytes()
            if not data:
                continue
            relative = f"{name}/{path.relative_to(source).as_posix()}"
            files[relative] = data
            manifest.update(relative.encode())
            manifest.update(b"\0")
            manifest.update(hashlib.sha256(data).digest())
            selected += 1
            total += len(data)
        packages[name] = {"files": selected, "bytes": total}
    require(bool(files), "The selected source corpus is empty")
    return files, {"packages": packages, "files": len(files), "bytes": sum(map(len, files.values())),
                   "manifest_sha256": manifest.hexdigest()}


def benchmark(
    variant: Variant,
    parent: Path,
    fixture: LoopbackProvider,
    options: Options,
    corpus: dict[str, bytes],
    snapshot: Path,
    *,
    warm: bool,
) -> Json:
    workloads: dict[str, Json] = {}
    footprints: dict[str, object] = {}
    with project(variant, parent / "p", fixture, options, 0, corpus, ann=True) as instance:
        print(f"{variant.label}: first search / index + ANN training", file=sys.stderr, flush=True)
        cold = measure(fixture, [partial(instance.search, TOPICS[0], mode="ann")])
        cold.result_digest = None
        workloads["cold_index_train_cli"] = summarize(cold)
        status = instance.run("status")
        require(status["mode"] == "ann", f"Expected trained IVF: {status}")
        require(cast(int, status["files"]) > len(corpus) * 0.9, f"Unexpected corpus counts: {status}")
        footprints["fresh"] = shutdown_metrics(instance)
        print(f'{variant.label}: cold {cold.durations_ms[0]:.1f} ms, files={status["files"]} '
              f'vectors={status["vectors"]}', file=sys.stderr, flush=True)
        if not warm:
            return {"workloads": workloads, "footprint": footprints, "status": status,
                    "config_overrides": variant.settings}
        database = instance.state / "index.db"
        if snapshot.exists():
            shutil.copyfile(snapshot, database)
        else:
            shutil.copyfile(database, snapshot)
        print(f"{variant.label}: reopen / shared trained search", file=sys.stderr, flush=True)
        workloads["reopen_ann_cli"] = summarize(measure(fixture, [partial(instance.search, TOPICS[1], mode="ann")]))
        with ExitStack() as stack:
            mcp = mcp_client(stack, instance)
            for mode in ("exact", "ann"):
                tag = f"fixture {mode}\n"
                sample = measure(fixture, [
                    partial(mcp.search, tag + TOPICS[i % len(TOPICS)] + f" [request {i + 1}]", mode=mode)
                    for i in range(options.samples)
                ])
                workloads[f"warm_{mode}_mcp"] = summarize(sample)
                print(f"{variant.label}: {mode} p50={workloads[f'warm_{mode}_mcp']['median_ms']:.2f} ms",
                      file=sys.stderr, flush=True)
        print(f"{variant.label}: one real header edit + distinct ANN search", file=sys.stderr, flush=True)
        name = next((name for name in corpus if name.endswith("/include/linux/sched.h")), next(iter(corpus)))
        code = instance.root / "mvec" / name
        before = code.read_bytes()
        n = min(options.samples, 12)
        edits = Sample([], 0, {}, None)
        for i in range(n):
            code.write_bytes(before + f"\n/* benchmark edit {i + 1} */\n".encode())
            instance.wait_pending()
            sample = measure(fixture, [partial(instance.search,
                                              f"regression in the scheduler interface {i + 1}", mode="ann")])
            edits.durations_ms.extend(sample.durations_ms)
            edits.elapsed_ms += sample.elapsed_ms
            for counter, count in sample.counters.items():
                edits.counters[counter] = edits.counters.get(counter, 0) + count
        workloads["edit_header_ann_cli"] = summarize(edits)
        footprints["shared_after_edits"] = shutdown_metrics(instance)
        return {"workloads": workloads, "footprint": footprints, "status": status,
                "config_overrides": variant.settings}


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--baseline", required=True, type=Path)
    parser.add_argument("--candidate", required=True, type=Path)
    parser.add_argument("--source", type=Path, action="append", required=True)
    parser.add_argument("--output", type=Path, required=True)
    parser.add_argument("--rtt-ms", type=float, default=20)
    parser.add_argument("--dimensions", type=int, default=256)
    parser.add_argument("--samples", type=int, default=12)
    parser.add_argument("--max-files", type=int)
    parser.add_argument("--skip-tuned", action="store_true")
    args = parser.parse_args()
    require(args.rtt_ms >= 0 and args.dimensions > 0 and args.samples > 0, "Arguments are out of range")
    variants = [
        Variant("baseline", args.baseline.resolve()),
        Variant("candidate", args.candidate.resolve()),
    ]
    if not args.skip_tuned:
        variants.append(Variant("candidate_tuned", args.candidate.resolve(),
                                {"embedding.batch_size": "128", "embedding.document_parallelism": "8"}))
    for variant in variants:
        require(variant.binary.is_file(), f"Missing binary: {variant.binary}")
    options = Options(args.samples, 1, 0, 0, args.dimensions, 1, args.rtt_ms, 1, 1, 1, frozenset(), None)
    corpus, metadata = corpus_from([path.resolve() for path in args.source], args.max_files)
    print(f"Corpus: {metadata}", file=sys.stderr, flush=True)
    output: Path = args.output.resolve()
    output.parent.mkdir(exist_ok=True, parents=True)
    (ROOT / ".temp").mkdir(exist_ok=True)
    results: dict[str, Json] = {}
    with TemporaryDirectory(prefix="kh", dir=ROOT / ".temp") as scratch, provider(options.rtt_ms) as fixture:
        root = Path(scratch)
        for variant in variants:
            path = root / variant.label
            path.mkdir()
            results[variant.label] = benchmark(variant, path, fixture, options, corpus, root / "reference.sqlite",
                                               warm=variant.label != "candidate_tuned")
            shared = {label: item for label, item in results.items() if label != "candidate_tuned"}
            report = {
                "schema_version": 1, "host": host(), "corpus": metadata,
                "settings": {"rtt_ms": options.rtt_ms, "dimensions": options.dimensions, "samples": options.samples},
                "binaries": {entry.label: str(entry.binary) for entry in variants},
                "variants": results, "comparisons": compare(shared, "baseline"),
                "footprint_ratios": compare_footprints(shared, "baseline"),
            }
            output.write_text(json.dumps(report, indent=2) + "\n", encoding="utf-8")
    print(output)


if __name__ == "__main__":
    main()
