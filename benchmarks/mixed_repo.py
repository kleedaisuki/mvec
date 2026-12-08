#!/usr/bin/env python3
"""Measure concurrent agent search and independent editor saves on local MSYNC."""

from __future__ import annotations

import argparse
import hashlib
import json
import re
import shutil
import statistics
import time
from collections.abc import Sequence
from concurrent.futures import ThreadPoolExecutor
from contextlib import ExitStack
from dataclasses import asdict, dataclass, field
from itertools import pairwise
from pathlib import Path
from queue import SimpleQueue
from tempfile import TemporaryDirectory
from threading import Barrier, Lock
from typing import cast

from dense_repo import variant_from
from real_repo import NATURAL_QUERIES, Options, archive, configure, git
from run import (
    ROOT,
    Json,
    LoopbackProvider,
    Mcp,
    Project,
    Variant,
    counter_delta,
    digest_results,
    hits,
    host,
    mcp_client,
    percentile,
    provider,
    require,
)

PATHS = (
    "src/Msync.Compiler/Syntax/Parser.cs",
    "src/Msync.Compiler/Syntax/Lexer.cs",
    "src/Msync.Hir/Hpir/LlvmHpirLowerer.Futures.cs",
    "src/Msync.Cli/LanguageServer/Features/LanguageServer.Completion.cs",
    "src/Msync.Cli/Commands/CompilerStageCommands.cs",
    "src/Msync.Cli/Terminal/Completion/TypeCompletion.cs",
    "src/Msync.Compiler/Diagnostics/Diagnostics.cs",
    "src/Msync.Cli/Configuration/Configuration.cs",
)
MARKER = re.compile(r"\A// mvec-mixed: writer=([0-9]{2}) generation=([0-9]{6})\r?\n")
QUERY = "Find benchmark source for writer "
PROBE_QUERY = re.compile(re.escape(QUERY) + r"[0-9]{2}\b")


def mark(writer: int, generation: int, newline: str) -> str:
    return f"// mvec-mixed: writer={writer:02} generation={generation:06}{newline}"


def embedding_key(kind: str, text: str) -> str:
    if kind == "document" and (match := MARKER.match(text)):
        return QUERY + match[1]
    if kind == "query" and (match := PROBE_QUERY.match(text)):
        return match[0]
    return text


def elapsed_ms(start: int, stop: int) -> float:
    return (stop - start) / 1e6


@dataclass
class Source:
    writer: int
    path: str
    original: str
    newline: str
    versions: list[int] = field(default_factory=lambda: [0])
    lock: Lock = field(default_factory=Lock)

    @property
    def query(self) -> str:
        return QUERY + f"{self.writer:02}"

    def seed(self, root: Path) -> None:
        (root / self.path).write_bytes(
            (mark(self.writer, 0, self.newline) + self.original).encode()
        )

    def save(self, project: Project) -> None:
        temp = project.state / f"writer-{self.writer:02}.tmp"
        with self.lock:
            generation = len(self.versions)
        temp.write_bytes(
            (mark(self.writer, generation, self.newline) + self.original).encode()
        )
        with self.lock:
            temp.replace(project.root / self.path)
            self.versions.append(time.perf_counter_ns())

    def latest(self) -> tuple[int, int]:
        with self.lock:
            return len(self.versions) - 1, self.versions[-1]

    def count_behind(self, seen: int, before: int, started: int) -> tuple[int, float]:
        with self.lock:
            require(seen < len(self.versions), "Search exposed a source never saved")
            if seen < before:
                return before - seen, elapsed_ms(self.versions[seen + 1], started)
            return 0, 0.0

    def observed(self, result: Json) -> int:
        for hit in hits(result):
            if hit["path"] != self.path or hit["start_offset"] != 0:
                continue
            text = str(hit["chunk"])
            match = MARKER.match(text)
            require(
                bool(match and int(match[1]) == self.writer),
                f"Search returned a source header without its writer marker: {hit}",
            )
            assert match is not None
            require(
                self.original.startswith(text[match.end() :])
                and len(text.encode("utf-16-le")) // 2 == hit["end_offset"]
                and hit["start_line"] == 1,
                f"Search returned a torn source version or invalid UTF-16 range: {hit}",
            )
            return int(match[2])
        raise RuntimeError(
            f"Exact oracle query omitted the leading chunk of {self.path}"
        )


@dataclass(frozen=True)
class Load:
    agents: int
    duration: float
    write_interval_ms: float
    saves_per_edit: int
    save_gap_ms: float
    think_ms: float
    query_pool: int
    novel_every: int
    probe_every: int
    verify_own_saves: bool


@dataclass(frozen=True)
class Observation:
    category: str
    started: int
    ended: int
    saves_behind: int = 0
    age_ms: float = 0.0

    @property
    def latency_ms(self) -> float:
        return elapsed_ms(self.started, self.ended)


def load_sources(checkout: Path, paths: Sequence[str]) -> list[Source]:
    result = []
    for writer, path in enumerate(paths):
        source = checkout / path
        require(
            source.is_file()
            and not source.is_symlink()
            and source.resolve().is_relative_to(checkout),
            f"Choose a tracked source file in the archived tree: {path}",
        )
        original = source.read_bytes().decode("utf-8-sig")
        result.append(
            Source(writer, path, original, "\r\n" if "\r\n" in original[:512] else "\n")
        )
    return result


def search(client: Mcp, query: str, consistency: str | None = None) -> Json:
    arguments: Json = {"query": query, "mode": "exact", "top_k": 10}
    if consistency is not None:
        arguments["consistency"] = consistency
    return client.tool("mvec_search", arguments)


def pause_until(target: int) -> None:
    remaining = target - time.perf_counter_ns()
    if remaining > 0:
        time.sleep(remaining / 1e9)


def paced_writes(
    project: Project,
    source: Source,
    options: Load,
    gate: Barrier,
    start: list[int],
    saved: SimpleQueue[tuple[int, int] | None] | None,
) -> None:
    period = round(options.write_interval_ms * 1e6)
    gap = round(options.save_gap_ms * 1e6)
    gate.wait()
    # Stagger editors so the working tree stays dirty across many searches.
    begin = start[0]
    offset = period * source.writer // options.agents
    end = begin + round(options.duration * 1e9)
    try:
        for scheduled in range(
            begin + offset, end - options.saves_per_edit * gap, period
        ):
            for save in range(options.saves_per_edit):
                pause_until(scheduled + save * gap)
                source.save(project)
            if saved is not None:
                saved.put(source.latest())
    finally:
        if saved is not None:
            saved.put(None)


def validate_order(result: Json) -> None:
    scores = [float(cast(float, hit["score"])) for hit in hits(result)]
    require(
        bool(scores) and all(a >= b for a, b in pairwise(scores)),
        "Unsorted exact response",
    )


def agent_searches(
    client: Mcp,
    agent: int,
    sources: Sequence[Source],
    options: Load,
    consistency: str | None,
    gate: Barrier,
    start: list[int],
) -> list[Observation]:
    samples: list[Observation] = []
    previous: dict[int, int] = {}
    gate.wait()
    end = start[0] + round(options.duration * 1e9)
    probe_number = 0
    while time.perf_counter_ns() < end:
        index = len(samples)
        novel = bool(options.novel_every and index % options.novel_every == 0)
        if index % options.probe_every == 0:
            source = sources[
                agent
                if options.verify_own_saves
                else (agent + probe_number) % len(sources)
            ]
            probe_number += 1
            query = source.query
            before, _ = source.latest()
            category = "source_version_distinct" if novel else "source_version"
        else:
            source = None
            query = NATURAL_QUERIES[(index + agent) % options.query_pool]
            category = "distinct" if novel else "repeated"
        if novel:
            query += f" Include related call sites (agent {agent}, turn {index})."
        started = time.perf_counter_ns()
        result = search(client, query, consistency)
        ended = time.perf_counter_ns()
        validate_order(result)
        if source is not None:
            seen = source.observed(result)
            require(
                seen >= previous.get(source.writer, 0),
                f"Agent {agent} went backwards on {source.path}",
            )
            previous[source.writer] = seen
            behind, age = source.count_behind(seen, before, started)
            samples.append(Observation(category, started, ended, behind, age))
        else:
            samples.append(Observation(category, started, ended))
        if options.think_ms:
            pause_until(ended + round(options.think_ms * 1e6))
    return samples


def verify_saved_versions(
    client: Mcp,
    source: Source,
    saved: SimpleQueue[tuple[int, int] | None],
    consistency: str | None,
    gate: Barrier,
) -> list[Observation]:
    samples: list[Observation] = []
    previous = 0
    gate.wait()
    while (edit := saved.get()) is not None:
        generation, saved_at = edit
        result = search(client, source.query, consistency)
        ended = time.perf_counter_ns()
        validate_order(result)
        seen = source.observed(result)
        require(
            seen >= previous and seen <= source.latest()[0],
            f"Invalid or decreasing post-save result for {source.path}: {seen}",
        )
        previous = seen
        samples.append(
            Observation("own_save", saved_at, ended, max(0, generation - seen))
        )
    return samples


def latencies(values: Sequence[float]) -> Json:
    return {
        "samples": len(values),
        "p50_ms": statistics.median(values) if values else None,
        "p95_ms": percentile(values, 0.95) if values else None,
        "p99_ms": percentile(values, 0.99) if values else None,
        "max_ms": max(values) if values else None,
    }


def mixed_load(
    project: Project,
    agents: Sequence[Mcp],
    verifiers: Sequence[Mcp],
    sources: Sequence[Source],
    options: Load,
    fixture: LoopbackProvider,
    consistency: str | None,
) -> Json:
    start: list[int] = []
    saved: list[SimpleQueue[tuple[int, int] | None] | None] = [
        SimpleQueue() if options.verify_own_saves else None for _ in sources
    ]
    tasks = len(agents) + len(sources) + len(verifiers)
    gate = Barrier(
        tasks + 1, action=lambda: start.append(time.perf_counter_ns()), timeout=30
    )
    counters = fixture.snapshot()
    with ThreadPoolExecutor(tasks) as pool:
        writers = [
            pool.submit(paced_writes, project, source, options, gate, start, queue)
            for source, queue in zip(sources, saved, strict=True)
        ]
        readers = [
            pool.submit(
                agent_searches,
                client,
                agent,
                sources,
                options,
                consistency,
                gate,
                start,
            )
            for agent, client in enumerate(agents)
        ]
        checks = [
            pool.submit(
                verify_saved_versions,
                client,
                sources[index],
                queue,
                "fresh" if consistency is not None else None,
                gate,
            )
            for index, client in enumerate(verifiers)
            if (queue := saved[index]) is not None
        ]
        gate.wait()
        samples = [observation for reader in readers for observation in reader.result()]
        for writer in writers:
            writer.result()
        post_save = [observation for check in checks for observation in check.result()]
    counts = counter_delta(counters, fixture.snapshot())
    end = start[0] + round(options.duration * 1e9)
    completed = sum(value.ended <= end for value in samples)
    probes = [value for value in samples if value.category.startswith("source_version")]
    stale = [value for value in probes if value.saves_behind]
    saves = sum(source.latest()[0] for source in sources)
    require(
        not verifiers or len(post_save) * options.saves_per_edit == saves,
        "Every save burst must have one post-save probe",
    )
    return {
        "latency": latencies([value.latency_ms for value in samples]),
        **(
            {
                "post_save_fresh": {
                    "save_to_response": latencies(
                        [value.latency_ms for value in post_save]
                    ),
                    "visible_at_or_after_own_save": sum(
                        value.saves_behind == 0 for value in post_save
                    ),
                    "completed_in_window": sum(
                        value.ended <= end for value in post_save
                    ),
                },
            }
            if post_save
            else {}
        ),
        "by_category": {
            name: latencies(
                [value.latency_ms for value in samples if value.category == name]
            )
            for name in (
                "repeated",
                "distinct",
                "source_version",
                "source_version_distinct",
            )
        },
        "completed_in_window": completed,
        "requests_per_second": completed / options.duration,
        "saves": saves,
        "document_inputs_per_save_during_window_and_inflight_search_tail": (
            counts.get("document_inputs", 0) / saves
        ),
        "provider": counts,
        "version_probes": {
            "samples": len(probes),
            "behind_at_submit": len(stale),
            "behind_fraction": len(stale) / len(probes),
            "max_saves_behind": max(value.saves_behind for value in probes),
            "age_of_first_missing_save_at_submit": latencies(
                [value.age_ms for value in stale]
            ),
        },
    }


def drain(client: Mcp, sources: Sequence[Source], fixture: LoopbackProvider) -> Json:
    observed: set[str] = set()
    delays: dict[str, float] = {}
    before = fixture.snapshot()
    begin = time.perf_counter_ns()
    expiry = time.monotonic() + 10
    while len(observed) != len(sources):
        require(
            time.monotonic() < expiry,
            "Fresh search did not converge to final saved versions",
        )
        for source in sources:
            if source.path not in observed:
                result = search(client, source.query)
                generation, saved = source.latest()
                if source.observed(result) == generation:
                    observed.add(source.path)
                    delays[source.path] = elapsed_ms(saved, time.perf_counter_ns())
        if len(observed) != len(sources):
            time.sleep(0.005)
    return {
        "duration_ms": elapsed_ms(begin, time.perf_counter_ns()),
        "last_save_to_fresh_observation_ms_by_path": delays,
        "provider": counter_delta(before, fixture.snapshot()),
    }


def verify_mode(
    project: Project, client: Mcp, source: Source, consistency: str | None
) -> Json:
    old, _ = source.latest()
    source.save(project)
    project.wait_pending()
    launched = time.perf_counter_ns()
    chosen = source.observed(search(client, source.query, consistency))
    selected_ms = elapsed_ms(launched, time.perf_counter_ns())
    require(
        chosen in (old, old + 1) if consistency in ("snapshot", "auto") else chosen == old + 1,
        f"Unexpected post-edit visibility: {consistency or 'default fresh'} returned {chosen}",
    )
    second = time.perf_counter_ns()
    fresh = source.observed(search(client, source.query))
    require(
        fresh == old + 1,
        "Fresh search after observed watcher event missed the isolated edit",
    )
    return {
        "selected_mode": consistency or "default fresh",
        "selected_observed_latest": chosen == old + 1,
        "selected_ms": selected_ms,
        "followup_fresh_ms": elapsed_ms(second, time.perf_counter_ns()),
    }


def measure(
    project: Project,
    sources: Sequence[Source],
    options: Load,
    fixture: LoopbackProvider,
    consistency: str | None,
) -> Json:
    with ExitStack() as stack:
        control = mcp_client(stack, project)
        queries = (*NATURAL_QUERIES, *(source.query for source in sources))
        warm = [search(control, query) for query in queries]
        for source, result in zip(sources, warm[len(NATURAL_QUERIES) :], strict=True):
            require(
                source.observed(result) == 0,
                "Warm checkpoint has the wrong initial version",
            )
        agents = [mcp_client(stack, project) for _ in range(options.agents)]
        verifiers = (
            [mcp_client(stack, project) for _ in sources]
            if options.verify_own_saves
            else []
        )
        load = mixed_load(
            project, agents, verifiers, sources, options, fixture, consistency
        )
        load["drain"] = drain(control, sources, fixture)
        load["footprint"] = project.footprint()
        load["initial_exact_digest"] = digest_results(warm)
        load["final_exact_digest"] = digest_results(
            [search(control, query) for query in queries]
        )
        load["isolated_visibility"] = verify_mode(
            project, control, sources[0], consistency
        )
        return load


def run_trial(
    replica: Project,
    checkpoint: Path,
    originals: Sequence[Source],
    load: Load,
    fixture: LoopbackProvider,
    consistency: str | None,
) -> Json:
    shutil.copyfile(checkpoint, replica.state / "index.db")
    sources = [
        Source(source.writer, source.path, source.original, source.newline)
        for source in originals
    ]
    try:
        return measure(replica, sources, load, fixture, consistency)
    finally:
        replica.stop()


def binary_identity(variant: Variant) -> dict[str, str]:
    with variant.binary.open("rb") as binary:
        return {
            "executable": str(variant.binary),
            "sha256": hashlib.file_digest(binary, "sha256").hexdigest(),
        }


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--repo", type=Path, default=Path.home() / "msync")
    parser.add_argument(
        "--revision", default="381aab66426dff4629b7fbc5c717d1cce442d5b7"
    )
    parser.add_argument(
        "--binary",
        action="append",
        required=True,
        metavar="LABEL=PATH",
        help="First binary builds the common flat checkpoint",
    )
    parser.add_argument(
        "--snapshot",
        action="append",
        default=[],
        metavar="LABEL",
        help="Send consistency=snapshot for the labeled binary",
    )
    parser.add_argument(
        "--fresh",
        action="append",
        default=[],
        metavar="LABEL",
        help="Send explicit consistency=fresh for the labeled binary",
    )
    parser.add_argument(
        "--auto",
        action="append",
        default=[],
        metavar="LABEL",
        help="Send consistency=auto for the labeled binary",
    )
    parser.add_argument(
        "--edit-file", action="append", default=[], metavar="PROJECT_RELATIVE_PATH"
    )
    parser.add_argument("--agents", type=int, default=8)
    parser.add_argument("--writers", type=int, default=4)
    parser.add_argument("--duration", type=float, default=4)
    parser.add_argument("--write-interval-ms", type=float, default=120)
    parser.add_argument("--saves-per-edit", type=int, default=3)
    parser.add_argument("--save-gap-ms", type=float, default=2)
    parser.add_argument("--think-ms", type=float, default=2)
    parser.add_argument("--query-pool", type=int, default=6)
    parser.add_argument(
        "--novel-every",
        type=int,
        default=9,
        help="Make every Nth turn distinct, including probes (0: all repeated; 1: all distinct)",
    )
    parser.add_argument("--probe-every", type=int, default=4)
    parser.add_argument(
        "--verify-own-saves",
        action="store_true",
        help="One file per agent; probe own file and independently issue fresh after each save burst",
    )
    parser.add_argument(
        "--document-rtt-ms",
        type=float,
        action="append",
        help="Document-response delay (may repeat; defaults to 40 ms)",
    )
    parser.add_argument("--query-rtt-ms", type=float, default=0)
    parser.add_argument("--dimensions", type=int, default=256)
    parser.add_argument("--batch-size", type=int, default=32)
    parser.add_argument("--runs", type=int, default=1)
    parser.add_argument("--telemetry", type=Path)
    parser.add_argument("--output", type=Path, required=True)
    args = parser.parse_args()
    binaries: list[Variant] = [variant_from(value) for value in args.binary]
    identities = {variant.label: binary_identity(variant) for variant in binaries}
    labels = {variant.label for variant in binaries}
    explicit_modes = {
        name: mode for mode in ("snapshot", "fresh", "auto") for name in getattr(args, mode)
    }
    require(
        len(labels) == len(binaries)
        and len(explicit_modes) == len(args.snapshot) + len(args.fresh) + len(args.auto)
        and explicit_modes.keys() <= labels,
        "Provide distinct binary labels and specify each labeled consistency mode once",
    )
    paths = (args.edit_file or PATHS)[: args.writers]
    require(
        1 <= args.writers <= min(len(paths), args.agents)
        and len(set(paths)) == len(paths)
        and all(not Path(path).is_absolute() for path in paths)
        and (not args.verify_own_saves or args.writers == args.agents)
        and args.agents <= 64
        and args.duration * 1000
        > args.write_interval_ms
        > args.saves_per_edit * args.save_gap_ms
        and args.save_gap_ms >= 0
        and args.saves_per_edit >= 1
        and args.think_ms >= 0
        and args.query_rtt_ms >= 0
        and args.novel_every >= 0
        and args.probe_every >= 2
        and 1 <= args.query_pool <= len(NATURAL_QUERIES)
        and 1 <= args.dimensions <= 16384
        and 1 <= args.batch_size <= 1024
        and args.runs > 0,
        "Invalid load settings: select enough distinct paths, keep editor bursts shorter than the interval, and use positive workload bounds",
    )
    delays: list[float] = (
        args.document_rtt_ms if args.document_rtt_ms is not None else [40.0]
    )
    require(
        len(set(delays)) == len(delays) and all(delay >= 0 for delay in delays),
        "Specify distinct nonnegative document delays",
    )
    repo = args.repo.resolve(strict=True)
    revision = (
        git(repo, "rev-parse", "--verify", f"{args.revision}^{{commit}}")
        .decode()
        .strip()
    )
    telemetry = args.telemetry.resolve() if args.telemetry else None
    load = Load(
        args.agents,
        args.duration,
        args.write_interval_ms,
        args.saves_per_edit,
        args.save_gap_ms,
        args.think_ms,
        args.query_pool,
        args.novel_every,
        args.probe_every,
        args.verify_own_saves,
    )
    result: dict[str, Json] = {}
    scratch = ROOT / ".temp"
    scratch.mkdir(exist_ok=True)
    with (
        TemporaryDirectory(prefix="mixed-", dir=scratch) as directory,
        provider(0, key=embedding_key) as fixture,
    ):
        root = Path(directory)
        tree = root / "source"
        archive(repo, revision, tree)
        originals = load_sources(tree, paths)
        for source in originals:
            source.seed(tree)
        opts = Options(
            repo,
            revision,
            args.dimensions,
            args.batch_size,
            0.0,
            0,
            frozenset(),
            NATURAL_QUERIES,
            "",
            telemetry,
            False,
        )
        seed = configure(binaries[0], root / "seed", tree, fixture, opts)
        try:
            seed.search("Find the main compiler entry point")
            status = seed.run("status")
            require(
                int(cast(int, status["vectors"])) > len(paths),
                "Unindexed source checkpoint",
            )
        finally:
            seed.stop()
        fixture.rtt = args.query_rtt_ms / 1000
        expected: Json = {}
        for delay in delays:
            fixture.document_rtt = delay / 1000
            by_delay: Json = {}
            result[f"{delay:g}_ms"] = by_delay
            for index in range(args.runs):
                ordered = binaries if index % 2 == 0 else list(reversed(binaries))
                for variant in ordered:
                    replica = configure(
                        variant,
                        root / f"{delay:g}-{index}-{variant.label}",
                        tree,
                        fixture,
                        opts,
                    )
                    metrics = run_trial(
                        replica,
                        seed.state / "index.db",
                        originals,
                        load,
                        fixture,
                        explicit_modes.get(variant.label),
                    )
                    for view in ("initial_exact_digest", "final_exact_digest", "saves"):
                        require(
                            expected.setdefault(view, metrics[view]) == metrics[view],
                            f"{variant.label}: changes to ordered quiescent ranking or write count: {view}",
                        )
                    rows = cast(list[Json], by_delay.setdefault(variant.label, []))
                    rows.append(metrics)
                    latency = cast(Json, metrics["latency"])
                    visibility = cast(Json, metrics["isolated_visibility"])
                    counters = cast(Json, metrics["provider"])
                    print(
                        f"{variant.label:12} doc_rtt={delay:g}ms run={index + 1} "
                        f"p50={latency['p50_ms']:.2f}ms p95={latency['p95_ms']:.2f}ms "
                        f"search/s={metrics['requests_per_second']:.2f} "
                        f"document_inputs={counters.get('document_inputs', 0)} "
                        f"isolated_latest={visibility['selected_observed_latest']}",
                        flush=True,
                    )
    args.output.parent.mkdir(exist_ok=True, parents=True)
    args.output.write_text(
        json.dumps(
            {
                "host": host(),
                "repo": str(repo),
                "revision": revision,
                "binaries": identities,
                "seed": status,
                "workload": asdict(load)
                | {
                    "paths": paths,
                    "dimensions": args.dimensions,
                    "batch_size": args.batch_size,
                    "query_rtt_ms": args.query_rtt_ms,
                    "consistency_overrides": explicit_modes,
                },
                "document_delay_ms": result,
            },
            ensure_ascii=False,
            indent=2,
        )
        + "\n",
        encoding="utf-8",
    )


if __name__ == "__main__":
    main()
