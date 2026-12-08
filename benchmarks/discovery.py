#!/usr/bin/env python3
"""Measure Native AOT discovery and indexing across a clean and generated-heavy tree."""

from __future__ import annotations

import argparse
import json
import statistics
import subprocess
import tempfile
import time
from pathlib import Path
from typing import cast

from run import (
    ROOT,
    Json,
    LoopbackProvider,
    Options,
    Variant,
    hits,
    project,
    provider,
    require,
)

OPTIONS = Options(1, 1, 48, 48, 256, 1, 0, 1, 1, 1, frozenset(), None)
QUERY = "DISCOVERY anchor local asynchronous parser"


def populate(root: Path, sources: int, artifacts: int, files_per_dir: int) -> None:
    (root / ".git").mkdir()
    (root / ".gitignore").write_text("generated/\n", encoding="utf-8")
    (root / "anchor.txt").write_text(QUERY, encoding="utf-8")
    for folder, count in (("source", sources), ("generated", artifacts)):
        for start in range(0, count, files_per_dir):
            directory = root / folder / f"{start // files_per_dir:03}"
            directory.mkdir(parents=True)
            for index in range(start, min(start + files_per_dir, count)):
                text = f"Document {folder}/{index}. " + (
                    "Pipeline compiler asynchronous lowering. " * 18
                )
                (directory / f"{index:05}.txt").write_text(text, encoding="utf-8")


def ripgrep_paths(root: Path) -> int:
    result = subprocess.run(
        [
            "rg",
            "--files",
            "--hidden",
            "--no-ignore-global",
            "-g",
            "!.git",
            "-g",
            "!.gitignore",
            "-g",
            "!.mvec",
        ],
        cwd=root,
        capture_output=True,
        check=True,
    )
    return len(result.stdout.splitlines())


def sample(
    variant: Variant,
    root: Path,
    server: LoopbackProvider,
    sources: int,
    artifacts: int,
    files_per_dir: int,
) -> Json:
    with project(variant, root, server, OPTIONS, 0, {}) as app:
        populate(root, sources, artifacts, files_per_dir)
        rg_paths = ripgrep_paths(root)
        before = server.snapshot()
        start = time.perf_counter_ns()
        match = hits(app.search(QUERY, top_k=1))
        cold = (time.perf_counter_ns() - start) / 1e6
        require(
            bool(match) and match[0]["path"] == "anchor.txt",
            "cold query returned incorrect anchor",
        )
        after = server.snapshot()
        files = app.run("status", "--format", "json")["files"]
        app.stop()
        start = time.perf_counter_ns()
        match = hits(app.search(QUERY, top_k=1))
        reopen = (time.perf_counter_ns() - start) / 1e6
        require(
            bool(match) and match[0]["path"] == "anchor.txt",
            "reopen query returned incorrect anchor",
        )
        require(
            server.snapshot()["document_inputs"] == after["document_inputs"],
            "unchanged reopen sent document inputs",
        )
        exclude = variant.settings.get("index.respect_ignore_files") == "true"
        require(
            rg_paths == sources + 1
            and files == (rg_paths if exclude else sources + artifacts + 2),
            f"{variant.label}: rg/mvec coverage {rg_paths}/{files}",
        )
        return {
            "variant": variant.label,
            "source_files": sources,
            "artifact_files": artifacts,
            "files_per_dir": files_per_dir,
            "rg_files": rg_paths,
            "indexed_files": files,
            "document_inputs": after["document_inputs"] - before["document_inputs"],
            "cold_ms": cold,
            "reopen_ms": reopen,
        }


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--baseline", type=Path, required=True)
    parser.add_argument("--candidate", type=Path, required=True)
    parser.add_argument("--sources", type=int, default=960)
    parser.add_argument("--artifacts", type=int, default=2880)
    parser.add_argument("--files-per-dir", type=int, default=24)
    parser.add_argument("--repeats", type=int, default=3)
    parser.add_argument("--output", type=Path, required=True)
    args = parser.parse_args()
    require(
        min(args.sources, args.artifacts, args.files_per_dir, args.repeats) >= 1,
        "counts must be positive",
    )
    variants = [
        Variant("baseline", args.baseline.resolve()),
        Variant("legacy", args.candidate.resolve()),
        Variant(
            "ignore", args.candidate.resolve(), {"index.respect_ignore_files": "true"}
        ),
    ]
    rows: list[Json] = []
    with (
        tempfile.TemporaryDirectory(prefix="di", dir=ROOT / ".temp") as scratch,
        provider(0) as loop,
    ):
        for index in range(args.repeats):
            order = (
                variants[index % len(variants) :] + variants[: index % len(variants)]
            )
            for variant in order:
                for artifacts in (0, args.artifacts):
                    row = sample(
                        variant,
                        Path(scratch) / f"p{len(rows)}",
                        loop,
                        args.sources,
                        artifacts,
                        args.files_per_dir,
                    )
                    rows.append(row)
                    print(json.dumps(row), flush=True)
    print(
        "workload    variant  cold p50 ms  reopen p50 ms  document inputs  indexed files"
    )
    for artifacts in (0, args.artifacts):
        for variant in variants:
            group = [
                r
                for r in rows
                if r["artifact_files"] == artifacts and r["variant"] == variant.label
            ]
            cold = statistics.median(cast(float, r["cold_ms"]) for r in group)
            reopen = statistics.median(cast(float, r["reopen_ms"]) for r in group)
            workload = "generated" if artifacts else "clean"
            print(
                f"{workload:10}  {variant.label:7} {cold:12.1f} {reopen:14.1f} "
                f"{group[0]['document_inputs']:>16} {group[0]['indexed_files']:>14}"
            )
    args.output.parent.mkdir(exist_ok=True, parents=True)
    args.output.write_text(json.dumps(rows, indent=2) + "\n", encoding="utf-8")


if __name__ == "__main__":
    main()
