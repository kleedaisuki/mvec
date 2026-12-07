#!/usr/bin/env python3
"""Measure mvec against a committed local Git repository, using only loopback."""

from __future__ import annotations

import argparse
import json
import os
import shutil
import subprocess
import sys
import tarfile
from collections.abc import Callable
from contextlib import ExitStack
from dataclasses import dataclass
from functools import partial
from pathlib import Path
from tempfile import TemporaryDirectory

from run import (
    ROOT,
    Json,
    LoopbackProvider,
    Project,
    Sample,
    Variant,
    compare,
    hits,
    host,
    independent,
    mcp_client,
    measure,
    provider,
    require,
    shutdown_metrics,
    summarize,
)

NATURAL_QUERIES = (
    "Where does the compiler bind source patterns to types?",
    "How does the runtime select and initialize the LLVM ORC backend?",
    "Where are dominator trees updated after an edge changes?",
    "How are resumable compiler checkpoints serialized?",
    "Where are file copy plans bound to filesystem operations?",
    "How does the editor compute completions for type namespaces?",
    "Where does HPIR lowering turn high-level instructions into machine operations?",
    "How are build artifacts packaged with the standard library?",
    "Where do SSH transport failures get classified for retry?",
    "How are configuration values resolved between CLI flags and environment?",
    "Where are path conversions handled by the language frontend?",
    "Which optimizer pass removes dead stores and side effects?",
)
STAGES = ("reopen", "warm", "repeat", "trained", "edit")


@dataclass(frozen=True)
class Options:
    repo: Path
    revision: str
    dimensions: int
    batch_size: int
    rtt_ms: float
    samples: int
    stages: frozenset[str]
    queries: tuple[str, ...]
    edit_path: str
    telemetry: Path | None
    share_flat: bool


def git(repo: Path, *args: str) -> bytes:
    return subprocess.check_output(["git", "-C", str(repo), *args])


def archive(
    repo: Path, revision: str, destination: Path, paths: tuple[str, ...] = ()
) -> None:
    destination.mkdir()
    with subprocess.Popen(
        ["git", "-C", str(repo), "archive", "--format=tar", revision, "--", *paths],
        stdout=subprocess.PIPE,
    ) as child:
        assert child.stdout is not None
        with tarfile.open(fileobj=child.stdout, mode="r|") as files:
            files.extractall(destination, filter="data")
        require(child.wait() == 0, "git archive failed")


def configure(
    variant: Variant,
    checkout: Path,
    source: Path,
    fixture: LoopbackProvider,
    options: Options,
) -> Project:
    shutil.copytree(source, checkout, symlinks=True)
    env = os.environ.copy()
    for name in ("OPENROUTER_API_KEY", "VOYAGE_API_KEY", "MVEC_TELEMETRY_DIR"):
        env.pop(name, None)
    if options.telemetry is not None:
        env["MVEC_TELEMETRY_DIR"] = str(options.telemetry / variant.label)
    instance = Project(variant, checkout, env)
    output = instance.subprocess("init")
    require(output.returncode == 0, f"mvec init failed: {output.stdout}{output.stderr}")
    workers = variant.settings.get("embedding.document_parallelism", "4")
    (instance.state / "config.toml").write_text(
        f"""
[daemon]
idle_seconds = 600
[embedding]
provider = "openrouter"
model = "mongodb/voyage-code-4"
dimensions = {options.dimensions}
route = "voyageai"
endpoint = "{fixture.endpoint}"
batch_size = {options.batch_size}
document_parallelism = {workers}
[index]
chunk_chars = 1800
reconcile_seconds = 3600
[search]
mode = "exact"
train_min_vectors = 5000
probe = 0.1
candidates = 4
""",
        encoding="utf-8",
    )
    return instance


def first_chunk(text: str, chars: int = 1800) -> str:
    end = min(chars, len(text))
    if end < len(text):
        newline = max(text.rfind("\n", 0, end), text.rfind("\r", 0, end))
        if newline >= chars // 2:
            end = newline + 1
        if text[end - 1 : end + 1] == "\r\n":
            end += 1
    return text[:end]


def edit_case(instance: Project, options: Options, fixture: LoopbackProvider) -> Json:
    path = instance.root / options.edit_path
    require(
        not path.is_symlink() and path.resolve().is_relative_to(instance.root),
        "Invalid edit source",
    )
    original = path.read_bytes().decode("utf-8-sig")
    first = original[:1800]
    require(all(ord(char) < 0x10000 for char in first), "Choose a BMP UTF-8 edit file")

    def one(index: int) -> Sample:
        marker = f"// Benchmark replica edit {index}: narrow syntax classification.\n"
        updated = marker + original
        # The file belongs to this benchmark copy. A matching query is a
        # correctness oracle for the deterministic fixture after each edit.
        path.write_bytes(updated.encode("utf-8"))
        instance.wait_pending()

        def find_edit() -> Json:
            result = instance.search(first_chunk(updated))
            require(
                any(
                    hit["path"] == options.edit_path
                    and str(hit["chunk"]).startswith(marker)
                    for hit in hits(result)
                ),
                "Search missed the edited compiler source",
            )
            return result

        sample = measure(fixture, [find_edit])
        require(
            sample.counters.get("document_inputs", 0) > 0,
            "Expected changed document inputs",
        )
        return sample

    warm = first_chunk(original)
    unchanged = instance.search(warm, top_k=10)
    require(
        any(hit["path"] == options.edit_path for hit in hits(unchanged)),
        "Edit source did not rank",
    )
    return summarize(independent(fixture, one, min(options.samples, 12)))


def execute(
    variant: Variant,
    instance: Project,
    fixture: LoopbackProvider,
    options: Options,
    shared_ann: Path,
    shared_flat: Path,
    on_progress: Callable[[], None],
    workloads: dict[str, Json],
) -> dict[str, object]:
    first = options.queries[0]
    reused_flat = options.share_flat and shared_flat.exists()
    if reused_flat:
        shutil.copyfile(shared_flat, instance.state / "index.db")
    cold = measure(fixture, [partial(instance.search, first)])
    require(cold.result_digest is not None, "Cold search didn't return a ranked result")
    if reused_flat:
        require(
            cold.counters.get("document_inputs", 0) == 0,
            "Replay re-embedded the shared flat index",
        )
    else:
        workloads["cold_first_exact"] = summarize(cold)
    status = instance.run("status")
    require(
        status.get("initial_scan_complete") is True and status.get("vectors", 0) != 0,
        "The committed index is empty or only partially initialized",
    )
    if not reused_flat:
        on_progress()
    if "reopen" in options.stages:
        instance.stop()
        reopened = measure(fixture, [partial(instance.search, first)])
        require(
            reopened.counters.get("document_inputs", 0) == 0,
            "Reopen re-embedded unchanged files",
        )
        workloads["reopen_first_exact"] = summarize(reopened)
        on_progress()
    if options.stages.intersection(("warm", "repeat")):
        with ExitStack() as stack:
            mcp = mcp_client(stack, instance)
            if "warm" in options.stages:
                mcp.search("Warm the local retrieval connection")
                prompts = options.queries[1 : options.samples + 1] or (
                    first + " Explain the main entry point.",
                )
                workload = measure(
                    fixture, [partial(mcp.search, query) for query in prompts]
                )
                workloads["warm_mcp_distinct"] = summarize(workload)
            # Prime both the query-vector cache and any result cache that only
            # retains searches having an already shared or cached query vector.
            mcp.search(first)
            mcp.search(first)
            workloads["warm_mcp_repeat"] = summarize(
                measure(fixture, [partial(mcp.search, first)] * options.samples)
            )
        on_progress()
    flat = shutdown_metrics(instance)
    if options.share_flat and not reused_flat:
        shutil.copyfile(instance.state / "index.db", shared_flat)
    ann_metrics = None
    if "trained" in options.stages:
        config = instance.state / "config.toml"
        updated = config.read_text(encoding="utf-8").replace(
            'mode = "exact"', 'mode = "ann"'
        )
        config.write_text(updated, encoding="utf-8")
        train = measure(fixture, [partial(instance.search, first, mode="ann")])
        require(
            train.counters.get("document_inputs", 0) == 0,
            "Training re-embedded unchanged files",
        )
        require(
            instance.run("status").get("mode") == "ann", "Expected a trained IVF model"
        )
        workloads["train_existing_flat_index"] = summarize(train) | {
            "result_digest": None
        }
        on_progress()
        ann_metrics = shutdown_metrics(instance)
        database = instance.state / "index.db"
        if shared_ann.exists():
            shutil.copyfile(shared_ann, database)
        else:
            shutil.copyfile(database, shared_ann)
        with ExitStack() as stack:
            mcp = mcp_client(stack, instance)
            mcp.search("Warm the same trained index")
            for mode in ("exact", "ann"):
                prompts = options.queries[: options.samples]
                workloads[f"shared_trained_mcp_{mode}"] = summarize(
                    measure(
                        fixture,
                        [
                            partial(mcp.search, f"fixture {mode}\n{query}", mode=mode)
                            for query in prompts
                        ],
                    )
                )
        on_progress()
    if "edit" in options.stages:
        if "trained" in options.stages:
            instance.stop()
            config = instance.state / "config.toml"
            updated = config.read_text(encoding="utf-8").replace(
                'mode = "ann"', 'mode = "exact"'
            )
            config.write_text(updated, encoding="utf-8")
        workloads["edit_then_search"] = edit_case(instance, options, fixture)
        on_progress()
    return {
        "binary": str(variant.binary),
        "config_overrides": variant.settings,
        "workloads": workloads,
        "index_replayed": reused_flat,
        "index_status": status,
        "footprint_flat": flat,
        "footprint_trained": ann_metrics,
    }


def parse_args() -> tuple[list[Variant], Options, Path]:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--repo", required=True, type=Path)
    parser.add_argument("--revision", default="HEAD")
    parser.add_argument(
        "--binary", required=True, action="append", metavar="LABEL=PATH"
    )
    parser.add_argument(
        "--parallelism", default=[], action="append", metavar="LABEL=COUNT"
    )
    parser.add_argument("--dimensions", default=256, type=int)
    parser.add_argument("--batch-size", default=128, type=int)
    parser.add_argument("--rtt-ms", default=40.0, type=float)
    parser.add_argument("--samples", default=12, type=int)
    parser.add_argument("--stage", choices=STAGES, action="append", default=[])
    parser.add_argument(
        "--share-flat",
        action="store_true",
        help="Replay the first binary's flat checkpoint for later variants",
    )
    parser.add_argument("--query", action="append", default=[])
    parser.add_argument(
        "--edit-path", default="src/Msync.Compiler/Syntax/TypeSyntaxFacts.cs"
    )
    parser.add_argument("--telemetry", type=Path)
    parser.add_argument("--output", type=Path, required=True)
    args = parser.parse_args()
    require(
        1 <= args.dimensions <= 16384
        and 1 <= args.batch_size <= 128
        and args.rtt_ms >= 0
        and args.samples > 0,
        "Invalid dimensions, batch-size, response delay or sample count",
    )
    items: list[Variant] = []
    for assignment in args.binary:
        label, separator, path = assignment.partition("=")
        require(
            bool(separator and label and path)
            and label.isascii()
            and all(c.isalnum() or c in "_-" for c in label),
            "Use --binary LABEL=PATH",
        )
        require(
            all(variant.label != label for variant in items), "Duplicate variant label"
        )
        items.append(Variant(label, Path(path).resolve(strict=True)))
    labels = {item.label: item for item in items}
    for assignment in args.parallelism:
        label, separator, value = assignment.partition("=")
        require(
            bool(separator and value.isdigit())
            and label in labels
            and 1 <= int(value) <= 8,
            "Use --parallelism LABEL=COUNT (1 to 8)",
        )
        labels[label].settings["embedding.document_parallelism"] = value
    repo = args.repo.resolve(strict=True)
    revision = (
        git(repo, "rev-parse", "--verify", f"{args.revision}^{{commit}}")
        .decode()
        .strip()
    )
    edit = Path(args.edit_path)
    require(
        not edit.is_absolute() and ".." not in edit.parts,
        "Edit path must be inside the snapshot",
    )
    return (
        items,
        Options(
            repo,
            revision,
            args.dimensions,
            args.batch_size,
            args.rtt_ms,
            args.samples,
            frozenset(args.stage),
            tuple(args.query or NATURAL_QUERIES),
            edit.as_posix(),
            args.telemetry.resolve() if args.telemetry else None,
            args.share_flat,
        ),
        args.output.resolve(),
    )


def main() -> None:
    require(
        sys.platform.startswith("linux"),
        "The benchmark uses Linux /proc and SO_PEERCRED",
    )
    variants, options, output = parse_args()
    output.parent.mkdir(exist_ok=True, parents=True)
    results: dict[str, Json] = {}
    progress: dict[str, dict[str, Json]] = {}
    scratch = ROOT / ".temp"
    scratch.mkdir(exist_ok=True)
    checkout_stats: dict[str, int] = {}
    started = False

    def save() -> None:
        report = {
            "schema_version": 1,
            "host": host(),
            "corpus_name": options.repo.name,
            "corpus_git_sha": options.revision,
            "snapshot": checkout_stats,
            "settings": {
                "dimensions": options.dimensions,
                "batch_size": options.batch_size,
                "added_provider_ms": options.rtt_ms,
                "samples": options.samples,
                "stages": sorted(options.stages),
                "distinct_prompts": len(options.queries),
                "share_flat": options.share_flat,
            },
            "baseline": variants[0].label,
            "variants": results,
            "in_progress": progress,
            "comparisons": compare(results, variants[0].label) if started else {},
        }
        pending = output.with_suffix(output.suffix + ".tmp")
        pending.write_text(json.dumps(report, indent=2) + "\n", encoding="utf-8")
        pending.replace(output)

    with (
        TemporaryDirectory(prefix="real", dir=scratch) as root,
        provider(options.rtt_ms) as fixture,
    ):
        base = Path(root)
        source = base / "src"
        archive(options.repo, options.revision, source)
        files = [p for p in source.rglob("*") if not p.is_symlink() and p.is_file()]
        checkout_stats.update(
            files=len(files), bytes=sum(p.stat().st_size for p in files)
        )
        for index, variant in enumerate(variants):
            print(
                f"{variant.label}: {options.repo.name}@{options.revision[:12]} {checkout_stats}",
                flush=True,
            )
            instance = configure(variant, base / str(index), source, fixture, options)
            recorded: dict[str, Json] = {}
            progress[variant.label] = recorded

            def checkpoint(
                label: str = variant.label, measurements: dict[str, Json] = recorded
            ) -> None:
                name, result = next(reversed(measurements.items()))
                print(
                    f"{label}: {name} p50={result['median_ms']:.2f}ms {result['counters']}",
                    flush=True,
                )
                save()

            try:
                results[variant.label] = execute(
                    variant,
                    instance,
                    fixture,
                    options,
                    base / "ann.sqlite",
                    base / "flat.sqlite",
                    checkpoint,
                    recorded,
                )
                del progress[variant.label]
                started = True
                save()
            finally:
                instance.stop()


if __name__ == "__main__":
    main()
