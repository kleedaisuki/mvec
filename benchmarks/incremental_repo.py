#!/usr/bin/env python3
"""Replay local changes on identical native mvec checkpoints of real source."""

from __future__ import annotations

import argparse
import json
import re
import shutil
import sqlite3
import statistics
import sys
import time
from collections import Counter
from collections.abc import Callable, Sequence
from contextlib import ExitStack, closing
from dataclasses import dataclass
from pathlib import Path
from tempfile import TemporaryDirectory
from typing import cast

from dense_repo import variant_from
from real_repo import NATURAL_QUERIES, Options, archive, configure, git
from run import (
    ROOT,
    Json,
    LoopbackProvider,
    Project,
    Variant,
    counter_delta,
    digest_results,
    hits,
    host,
    mcp_client,
    parse,
    percentile,
    provider,
    require,
)

CASES = ("substitute", "prefix_insert", "prefix_delete", "rename", "edit_burst")
FUTURES_PREFIX = "futures_prefix"
FUTURES_SOURCE = Path("src/Msync.Hir/Hpir/LlvmHpirLowerer.Futures.cs")
MULTI_SUBSTITUTE = "multi_substitute"
TODO_AREAS = (
    "parser",
    "syntax",
    "switch",
    "source",
    "handle",
    "future",
    "borrow",
    "verify",
)
BREAKS = re.compile(r"\r\n|\r|\n")
SEARCH = Callable[[str], Json]


@dataclass(frozen=True)
class Edit:
    path: Path
    content: str
    affected: tuple[Path, ...]
    inserted_chars: int = 0


@dataclass(frozen=True)
class Stored:
    content: str
    start: int
    end: int
    first: int
    last: int


def edit_source(path: Path, original: str, scenario: str, sample: int) -> Edit:
    newline = "\r\n" if "\r\n" in original[:512] else "\n"
    if scenario == "rename":
        target = path.with_stem(f"{path.stem}.benchmark-{sample}")
        path.rename(target)
        return Edit(target, original, (path, target))
    if scenario == "prefix_delete":
        breaks = list(BREAKS.finditer(original))
        require(
            len(breaks) > sample,
            "Select a multiline source with enough lines for distinct deletions",
        )
        # The deleted prefix changes the UTF-16 offsets of all surviving lines.
        cut = breaks[sample].end()
        content = original[cut:]
        path.write_bytes(content.encode())
        return Edit(
            path, content, (path,), -(len(original[:cut].encode("utf-16-le")) // 2)
        )
    if scenario == "substitute":
        choices = [
            i
            for i in range(len(original) // 3, 0, -1)
            if original[i].isascii() and original[i].isalpha()
        ]
        require(len(choices) > sample // 25, "Select text with enough ASCII characters")
        cut = choices[sample // 25]
        letters = [chr(97 + i) for i in range(26) if chr(97 + i) != original[cut]]
        replacement = letters[sample % 25]
        content = original[:cut] + replacement + original[cut + 1 :]
        path.write_bytes(content.encode())
        return Edit(path, content, (path,))
    if scenario == FUTURES_PREFIX:
        # Preserve the width of the same real edit while keeping each initial
        # provider input novel across consecutive independent measurements.
        area = TODO_AREAS[sample] if sample < len(TODO_AREAS) else f"{sample:06}"
        prefix = f"// TODO({area}): Check when the new syntax can reuse an existing binding.{newline}"
    else:
        prefix = (
            f"// Benchmark {scenario} header revision {sample:03}: local compiler edit.{newline}"
            f"// Exercise reuse of intact source regions after their locations shift.{newline}"
            f"// Keep the checked-in source and its working tree untouched.{newline}"
        )
    if scenario == "edit_burst":
        # Save intermediate versions without a search/embedding trigger.
        for intermediate in range(11):
            comment = f"// Unqueried save {intermediate:02}.{newline}"
            path.write_bytes((comment + prefix + original).encode())
    content = prefix + original
    path.write_bytes(content.encode())
    return Edit(path, content, (path,), len(prefix))


def stored_chunks(project: Project, path: Path) -> list[Stored]:
    db = (project.state / "index.db").as_uri() + "?mode=ro"
    relative = path.relative_to(project.root).as_posix()
    with closing(sqlite3.connect(db, uri=True)) as reader:
        return [
            Stored(str(text), int(start), int(end), int(first), int(last))
            for text, start, end, first, last in reader.execute(
                """
                SELECT e.text,c.start_offset,c.end_offset,c.start_line,c.end_line
                FROM chunks c JOIN embeddings e ON e.id=c.embedding
                WHERE c.path=? ORDER BY c.start_offset
                """,
                (relative,),
            )
        ]


def line_breaks(text: str) -> int:
    return len(BREAKS.findall(text))


def validate_chunks(chunks: Sequence[Stored], content: str) -> None:
    encoded = content.encode("utf-16-le")
    previous = 0
    line = 1
    for chunk in chunks:
        require(
            previous <= chunk.start < chunk.end, "Chunk ranges overlap or are empty"
        )
        gap = encoded[2 * previous : 2 * chunk.start].decode("utf-16-le")
        require(
            not gap or gap.isspace(), "Visible source omitted between published chunks"
        )
        actual = encoded[2 * chunk.start : 2 * chunk.end].decode("utf-16-le")
        require(
            actual == chunk.content,
            "Published chunk has incorrect current UTF-16 offsets or stale text",
        )
        line += line_breaks(gap)
        following = line + line_breaks(actual)
        require(
            chunk.first == line
            and chunk.last == following - int(actual.endswith(("\r", "\n"))),
            "Published chunk has incorrect current line numbers",
        )
        line, previous = following, chunk.end
    last = encoded[2 * previous :].decode("utf-16-le")
    require(not last or last.isspace(), "Visible source omitted after final chunk")


def validate_hits(result: Json, project: Project, edits: Sequence[Edit]) -> None:
    prior = float("inf")
    retired = {path for edit in edits for path in edit.affected if path != edit.path}
    for hit in hits(result):
        score = float(cast(float, hit["score"]))
        require(score <= prior, "Exact result is outside descending score order")
        prior = score
        path = project.root / str(hit["path"])
        require(
            path.is_file(),
            f"Search returned a file no longer in the working copy: {path.name}",
        )
        require(
            path not in retired,
            "Search returned the retired path",
        )
        raw = path.read_bytes()
        encoding = (
            "utf-16" if raw.startswith((b"\xff\xfe", b"\xfe\xff")) else "utf-8-sig"
        )
        content = raw.decode(encoding).encode("utf-16-le")
        start = 2 * cast(int, hit["start_offset"])
        end = 2 * cast(int, hit["end_offset"])
        require(
            content[start:end].decode("utf-16-le") == hit["chunk"],
            "Search returned stale hit text or offsets",
        )


class TraceCursor:
    def __init__(self, path: Path) -> None:
        self.path = path
        self.offsets: dict[Path, int] = {}

    def new(self) -> list[Json]:
        records: list[Json] = []
        for path in self.path.glob("*.jsonl"):
            with path.open("rb") as stream:
                stream.seek(self.offsets.get(path, 0))
                while data := stream.readline():
                    if not data.endswith(b"\n"):
                        break
                    records.append(parse(data))
                    self.offsets[path] = stream.tell()
        return records


def aggregate(samples: Sequence[Json], results: Sequence[Json]) -> Json:
    latencies = [float(cast(float, sample["wall_ms"])) for sample in samples]
    totals: Counter[str] = Counter[str]()
    writes: list[int] = []
    document_inputs: list[int] = []
    for row in samples:
        provider_counts = cast(dict[str, int], row["provider"])
        totals.update(provider_counts)
        document_inputs.append(provider_counts.get("document_inputs", 0))
        writes.append(cast(dict[str, int], row["daemon_io"]).get("write_bytes", 0))
    return {
        "median_ms": statistics.median(latencies),
        "p95_ms": percentile(latencies, 0.95),
        "samples": list(samples),
        "provider_total": dict(totals),
        "median_document_inputs_per_edit": statistics.median(document_inputs),
        "median_daemon_write_bytes": statistics.median(writes),
        "result_digest": digest_results(results),
    }


def checkpoint_copy(instance: Project, checkpoint: Path) -> None:
    instance.stop()
    require(
        not (instance.state / "index.db-wal").exists(),
        "SQLite checkpoint is still busy",
    )
    shutil.copyfile(checkpoint, instance.state / "index.db")


def io_counters(pid: int) -> Counter[str]:
    fields = Path(f"/proc/{pid}/io").read_text().splitlines()
    return Counter(
        {name: int(value) for name, value in (line.split(":", 1) for line in fields)}
    )


def wait_pending(instance: Project, count: int) -> None:
    deadline = time.monotonic() + 10
    while cast(int, instance.run("status")["pending_paths"]) < count:
        require(
            time.monotonic() < deadline, "Not all benchmark edits reached the watcher"
        )
        time.sleep(0.005)


def multi_sources(source: Path, exemplar: Path, count: int) -> list[Path]:
    candidates = [
        path
        for path in (source / exemplar.parts[0]).rglob("*" + exemplar.suffix)
        if not path.is_symlink()
        and path.is_file()
        and "Generated" not in path.relative_to(source).parts
        and 6400 <= path.stat().st_size <= 2 * 1024 * 1024
    ]
    ordered = sorted(
        candidates, key=lambda path: (-path.stat().st_size, path.as_posix())
    )
    require(
        len(ordered) >= count,
        "The selected archive does not have enough real source files for multi_substitute",
    )
    return [path.relative_to(source) for path in ordered[:count]]


def run_case(
    instance: Project,
    source_paths: Sequence[Path],
    fixture: LoopbackProvider,
    search: SEARCH,
    scenario: str,
    count: int,
    telemetry: TraceCursor | None,
    serial: int,
    repeat_query: bool,
    checkpoint: Path | None,
) -> Json:
    # Preserve the source's UTF-8 bytes/newlines while resetting benchmark edits.
    original_bytes = {path: path.read_bytes() for path in source_paths}
    original = {path: data.decode("utf-8-sig") for path, data in original_bytes.items()}
    operation = "substitute" if scenario == MULTI_SUBSTITUTE else scenario
    samples: list[Json] = []
    results: list[Json] = []
    phrase = f"Find parser syntax handling and token lookahead: {scenario}"
    if repeat_query:
        search(phrase)
    for sample in range(count):
        previous = {path: stored_chunks(instance, path) for path in source_paths}
        for path, chunks in previous.items():
            validate_chunks(chunks, original[path])
        clock = time.perf_counter_ns()
        edits = {
            path: edit_source(path, original[path], operation, serial + sample)
            for path in source_paths
        }
        save_ms = (time.perf_counter_ns() - clock) / 1e6
        wait_pending(instance, len(edits))
        if telemetry is not None:
            telemetry.new()
        pid = instance.pid()
        io_before = io_counters(pid)
        counters = fixture.snapshot()
        query = phrase if repeat_query else f"{phrase} check {serial + sample}"
        clock = time.perf_counter_ns()
        result = search(query)
        wall_ms = (time.perf_counter_ns() - clock) / 1e6
        provider_delta = counter_delta(counters, fixture.snapshot())
        io_delta = counter_delta(io_before, io_counters(pid))
        refreshes = (
            [event for event in telemetry.new() if event.get("event") == "refresh"]
            if telemetry
            else []
        )
        validate_hits(result, instance, list(edits.values()))
        chunks_after = 0
        reused = 0
        for path, edit in edits.items():
            current = stored_chunks(instance, edit.path)
            validate_chunks(current, edit.content)
            if edit.path != path:
                require(
                    not stored_chunks(instance, path),
                    "Renamed source remains indexed under old path",
                )
            chunks_after += len(current)
            old_contents = {row.content for row in previous[path]}
            reused += sum(row.content in old_contents for row in current)
        samples.append(
            {
                "wall_ms": wall_ms,
                "save_ms": save_ms,
                "provider": provider_delta,
                "daemon_io": io_delta,
                "prior_chunks": sum(map(len, previous.values())),
                "published_chunks": chunks_after,
                "reused_chunk_texts": reused,
                "shifted_utf16_prefix": sum(
                    edit.inserted_chars for edit in edits.values()
                ),
                "refreshes": refreshes,
            }
        )
        results.append(result)
        for path, edit in edits.items():
            if edit.path != path:
                edit.path.rename(path)
            else:
                path.write_bytes(original_bytes[path])
        if checkpoint is None:
            wait_pending(instance, len(edits))
            search("Reset benchmark source before next edit")
        else:
            # A width-preserving sequence of prefix edits can otherwise
            # populate the old shifted suffix in the history cache and hide
            # boundary drift on later samples.
            checkpoint_copy(instance, checkpoint)
            prepare_before = fixture.snapshot()
            delay = fixture.rtt
            fixture.rtt = 0
            try:
                search(
                    phrase if repeat_query else "Reopen shared source before next edit"
                )
            finally:
                fixture.rtt = delay
            setup = counter_delta(prepare_before, fixture.snapshot())
            require(
                setup.get("document_inputs", 0) == 0,
                "Restoring the checkpoint should reuse every document",
            )
    return aggregate(samples, results) | {
        "edited_paths": [
            path.relative_to(instance.root).as_posix() for path in source_paths
        ]
    }


def write_report(destination: Path, report: Json) -> None:
    pending = destination.with_suffix(".json.tmp")
    pending.write_text(json.dumps(report, indent=2) + "\n", encoding="utf-8")
    pending.replace(destination)


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--repo", type=Path, default=Path.home() / "msync")
    parser.add_argument(
        "--revision", default="381aab66426dff4629b7fbc5c717d1cce442d5b7"
    )
    parser.add_argument(
        "--binary", action="append", required=True, metavar="LABEL=PATH"
    )
    parser.add_argument("--path", default="src/Msync.Compiler/Syntax/Parser.cs")
    parser.add_argument(
        "--tree",
        action="append",
        default=[],
        metavar="PATH",
        help="Limit the Git archive to selected paths",
    )
    parser.add_argument(
        "--stable",
        action="append",
        default=[],
        metavar="LABEL",
        help="Set index.chunking=stable for this variant after copying the original checkpoint",
    )
    parser.add_argument("--client", choices=("mcp", "cli"), action="append")
    parser.add_argument(
        "--case", choices=(*CASES, FUTURES_PREFIX, MULTI_SUBSTITUTE), action="append"
    )
    parser.add_argument(
        "--edit-files",
        type=int,
        default=12,
        help="Number of real files changed by multi_substitute",
    )
    parser.add_argument(
        "--repeat-query",
        action="store_true",
        help="Prime the same query before the timed edits",
    )
    parser.add_argument(
        "--fresh-samples",
        action="store_true",
        help="Reopen the original SQLite checkpoint between timed edits",
    )
    parser.add_argument("--rtt-ms", type=float, action="append")
    parser.add_argument("--samples", type=int, default=4)
    parser.add_argument("--dimensions", type=int, default=256)
    parser.add_argument("--batch-size", type=int, default=32)
    parser.add_argument("--telemetry", type=Path)
    parser.add_argument("--output", type=Path, required=True)
    args = parser.parse_args()
    require(
        sys.platform.startswith("linux"),
        "The benchmark uses Linux /proc and SO_PEERCRED",
    )
    variants = [variant_from(spec) for spec in args.binary]
    require(
        len({v.label for v in variants}) == len(variants),
        "Choose unique variant labels",
    )
    stable = frozenset(args.stable)
    require(stable <= {variant.label for variant in variants}, "Unknown --stable label")
    repo = args.repo.resolve(strict=True)
    revision = (
        git(repo, "rev-parse", "--verify", f"{args.revision}^{{commit}}")
        .decode()
        .strip()
    )
    require(
        args.samples > 0
        and 1 <= args.dimensions <= 16384
        and 1 <= args.batch_size <= 128
        and 2 <= args.edit_files <= 128,
        "Invalid sample count, dimensions or batch size",
    )
    cases = args.case or CASES
    clients = args.client or ("mcp", "cli")
    delays = args.rtt_ms or [0.0, 40.0]
    require(all(delay >= 0 for delay in delays), "Delay must be nonnegative")
    source_relative = Path(args.path)
    selected_sources = {
        FUTURES_SOURCE if case == FUTURES_PREFIX else source_relative
        for case in cases
        if case != MULTI_SUBSTITUTE
    }
    require(
        not source_relative.is_absolute() and ".." not in source_relative.parts,
        "Edit path must be relative",
    )
    output: Path = args.output.resolve()
    output.parent.mkdir(exist_ok=True, parents=True)
    scratch = ROOT / ".temp"
    scratch.mkdir(exist_ok=True)
    opts = Options(
        repo,
        revision,
        args.dimensions,
        args.batch_size,
        0.0,
        args.samples,
        frozenset(),
        NATURAL_QUERIES,
        str(source_relative),
        args.telemetry.resolve() if args.telemetry else None,
        True,
    )
    variants_result: dict[str, Json] = {}
    report: Json = {
        "schema": 1,
        "host": host(),
        "commit": revision,
        "edit_path": str(source_relative),
        "archive_paths": args.tree,
        "dimensions": args.dimensions,
        "batch_size": args.batch_size,
        "samples_per_case": args.samples,
        "query_mode": "repeat" if args.repeat_query else "distinct",
        "independent_document_history": args.fresh_samples,
        "variants": variants_result,
    }
    with (
        TemporaryDirectory(prefix="incr", dir=scratch) as rootname,
        provider(0.0) as fixture,
    ):
        root = Path(rootname)
        source = root / "source"
        archive(repo, revision, source, tuple(args.tree))
        many_paths = (
            multi_sources(source, source_relative, args.edit_files)
            if MULTI_SUBSTITUTE in cases
            else []
        )
        selected_sources.update(many_paths)
        sources: dict[str, dict[str, int]] = {}
        for path in sorted(selected_sources):
            source_file = source / path
            require(
                source_file.is_file() and not source_file.is_symlink(),
                f"Choose a regular file in the archived source: {path}",
            )
            sources[path.as_posix()] = {"snapshot_bytes": source_file.stat().st_size}
        report["sources"] = sources
        seed = configure(
            Variant("seed", variants[0].binary), root / "seed", source, fixture, opts
        )
        try:
            seed.search("Warm the baseline source snapshot")
            report["initial_index_status"] = seed.run("status")
            for name, stats in sources.items():
                stats["prior_chunks"] = len(stored_chunks(seed, seed.root / name))
        finally:
            seed.stop()
        for ordinal, variant in enumerate(variants):
            instance = configure(
                variant, root / f"case{ordinal}", source, fixture, opts
            )
            if variant.label in stable:
                config = instance.state / "config.toml"
                config.write_text(
                    config.read_text(encoding="utf-8").replace(
                        "[index]", '[index]\nchunking = "stable"', 1
                    ),
                    encoding="utf-8",
                )
            shutil.copyfile(seed.state / "index.db", instance.state / "index.db")
            fixture.rtt = 0
            counts = fixture.snapshot()
            by_case: Json = {}
            variants_result[variant.label] = {
                "binary": str(variant.binary),
                "chunking": "stable" if variant.label in stable else "default",
                "cases": by_case,
            }
            try:
                instance.search("Resolve any changes before timing")
                variants_result[variant.label]["warmup_provider"] = counter_delta(
                    counts, fixture.snapshot()
                )
                cursor = (
                    TraceCursor(opts.telemetry / variant.label)
                    if opts.telemetry
                    else None
                )
                with ExitStack() as stack:
                    mcp = mcp_client(stack, instance) if "mcp" in clients else None
                    for delay_idx, delay in enumerate(delays):
                        fixture.rtt = delay / 1000
                        for client_index, client in enumerate(clients):
                            search: SEARCH
                            if client == "mcp":
                                assert mcp is not None
                                search = mcp.search
                            else:
                                search = instance.search
                            for scenario in cases:
                                key = f"{client}/{delay:g}ms/{scenario}"
                                serial = (
                                    delay_idx * len(clients) + client_index
                                ) * args.samples
                                paths = (
                                    many_paths
                                    if scenario == MULTI_SUBSTITUTE
                                    else [FUTURES_SOURCE]
                                    if scenario == FUTURES_PREFIX
                                    else [source_relative]
                                )
                                result = run_case(
                                    instance,
                                    [instance.root / path for path in paths],
                                    fixture,
                                    search,
                                    scenario,
                                    args.samples,
                                    cursor,
                                    serial,
                                    args.repeat_query,
                                    seed.state / "index.db"
                                    if args.fresh_samples
                                    else None,
                                )
                                by_case[key] = result
                                print(
                                    f"{variant.label} {key} {result['median_ms']:.2f}ms "
                                    f"{result['provider_total']}",
                                    flush=True,
                                )
                                write_report(output, report)
            finally:
                instance.stop()


if __name__ == "__main__":
    main()
