#!/usr/bin/env python3
"""Replay real dense embeddings through published mvec binaries on Linux.

The setup imports a flat checkpoint directly, outside timing, then uses normal
daemon startup, reconciliation, embedding HTTP, and Unix IPC for every query.
The HDF5 tractable replay format is the public ANN-Benchmarks dataset format.
"""

from __future__ import annotations

import argparse
import fcntl
import hashlib
import json
import math
import os
import shutil
import signal
import socket
import sqlite3
import statistics
import subprocess
import tempfile
import time
from collections import Counter
from collections.abc import Iterator
from concurrent.futures import ThreadPoolExecutor
from contextlib import closing, contextmanager
from dataclasses import dataclass, field
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path
from threading import Event, Lock, Thread
from typing import cast

import h5py  # type: ignore[import-untyped]
import numpy as np
from numpy.typing import NDArray
from run import ROOT, Json, hits, host, object_from, parse, receive_chunks, require

Matrix = NDArray[np.float32]
SCHEMA = """
CREATE TABLE metadata(key TEXT PRIMARY KEY, value TEXT NOT NULL) WITHOUT ROWID;
CREATE TABLE files(path TEXT PRIMARY KEY, hash TEXT NOT NULL, recipe TEXT NOT NULL) WITHOUT ROWID;
CREATE TABLE embeddings(id INTEGER PRIMARY KEY, hash TEXT NOT NULL UNIQUE, text TEXT NOT NULL, vector BLOB NOT NULL);
CREATE TABLE chunks(
    path TEXT NOT NULL REFERENCES files(path) ON DELETE CASCADE,
    embedding INTEGER NOT NULL REFERENCES embeddings(id),
    start_offset INTEGER NOT NULL, end_offset INTEGER NOT NULL,
    start_line INTEGER NOT NULL, end_line INTEGER NOT NULL,
    PRIMARY KEY(path, start_offset)
) WITHOUT ROWID;
CREATE INDEX chunks_embedding ON chunks(embedding);
CREATE VIRTUAL TABLE vectors USING vec1(vector);
INSERT INTO vectors(cmd,arg) VALUES('rebuild','{"index":"flat","distance":"cos"}');
INSERT INTO metadata VALUES('mode','exact'),('space','benchmark');
"""

CHUNK_CHARS = 128
MODEL = "ann-benchmarks-replay"
TIMEOUT = 900.0


def fingerprint_url(url: str, dimensions: int) -> str:
    return sha(f"v2\nvoyage\n{url}\n{MODEL}\n{dimensions}\n")


def sha(text: str) -> str:
    return hashlib.sha256(text.encode()).hexdigest()


def pathname(row: int) -> str:
    return f"data/{row // 2048:05}/{row:08}.txt"


def content(row: int, revision: int = 0) -> str:
    return f"vector {row} revision {revision}\n"


def index_from_path(path: str) -> int:
    return int(Path(path).stem)


def sanitize(rows: Matrix) -> tuple[Matrix, NDArray[np.intp]]:
    norms = np.linalg.norm(rows, axis=1)
    keep = np.flatnonzero(np.isfinite(norms) & (norms > 0))
    if keep.size != rows.shape[0]:
        rows = rows[keep]
        norms = norms[keep]
    rows /= norms[:, None]
    return rows, keep


@dataclass(frozen=True)
class Case:
    name: str
    binary: Path
    algorithm: str
    consistency: str
    hints: dict[str, int | float]
    ready_modes: set[str]


@dataclass
class Corpus:
    source: Path
    vectors: Matrix
    queries: Matrix
    labels: list[set[int]]
    size: int
    skipped_vectors: int
    skipped_queries: int
    chunks_per_file: int

    @property
    def dimensions(self) -> int:
        return int(self.vectors.shape[1])

    @property
    def file_count(self) -> int:
        return math.ceil(self.size / self.chunks_per_file)

    def file_rows(self, index: int) -> range:
        return range(index * self.chunks_per_file, min(self.size, (index + 1) * self.chunks_per_file))

    def chunk(self, row: int, revision: int = 0) -> str:
        line = content(row, revision)
        return line if self.chunks_per_file == 1 else line.rstrip("\n").ljust(CHUNK_CHARS - 1) + "\n"

    def file_content(self, index: int, revision: int = 0) -> str:
        return "".join(self.chunk(row, revision) for row in self.file_rows(index))


def load_corpus(path: Path, size: int, count: int, k: int, seed: int, chunks_per_file: int) -> Corpus:
    with h5py.File(path, "r") as file:
        train = file["train"]
        test = file["test"]
        if file.attrs.get("distance") != "angular":
            raise ValueError("This benchmark requires angular-distance vectors")
        if size == 0:
            size = int(train.shape[0])
        if size > train.shape[0] or count > test.shape[0] or k > size:
            raise ValueError("Requested workload is larger than the public dataset")
        vectors, rows = sanitize(np.asarray(train[:size], dtype=np.float32))
        test_vectors, tests = sanitize(np.asarray(test, dtype=np.float32))
        if k > math.ceil(len(rows) / chunks_per_file) or count > len(tests):
            raise ValueError("The remaining finite, nonzero rows are fewer than requested")
        random = np.random.default_rng(seed)
        choices = np.sort(random.choice(len(tests), size=count, replace=False))
        queries = test_vectors[choices]
        labels: list[set[int]] = [set() for _ in queries]
        if size == train.shape[0] and k <= file["neighbors"].shape[1]:
            remap = np.full(size, -1, dtype=np.intp)
            remap[rows] = np.arange(len(rows)) // chunks_per_file
            for idx, neighbors in enumerate(file["neighbors"][tests[choices]]):
                mapped = remap[neighbors[(neighbors >= 0) & (neighbors < size)]]
                # The public labels are point IDs. The first occurrence is
                # the best matching chunk when several points share a file.
                found = list(dict.fromkeys(mapped[mapped >= 0]))[:k]
                if len(found) == k:
                    labels[idx] = set(map(int, found))
        missing = np.asarray([idx for idx, expected in enumerate(labels) if not expected], dtype=np.intp)
        if missing.size:
            starts = np.arange(0, len(rows), chunks_per_file)
            for block in np.array_split(missing, math.ceil(len(missing) / 16)):
                ranks = np.maximum.reduceat(queries[block] @ vectors.T, starts, axis=1)
                nearest = np.argpartition(ranks, -k, axis=1)[:, -k:]
                for position, found in zip(block, nearest, strict=True):
                    labels[int(position)] = set(map(int, found))
        return Corpus(
            path,
            vectors,
            queries,
            labels,
            len(rows),
            int(size - len(rows)),
            int(test.shape[0] - len(tests)),
            chunks_per_file,
        )


def seed_checkpoint(checkpoint: Path, extension: Path, project: Path, corpus: Corpus) -> None:
    with closing(sqlite3.connect(checkpoint)) as db:
        db.enable_load_extension(True)
        db.load_extension(str(extension))
        db.enable_load_extension(False)
        db.executescript("PRAGMA journal_mode=memory; PRAGMA synchronous=off; PRAGMA cache_size=-262144;" + SCHEMA)
        with db:
            for first_file in range(0, corpus.file_count, 2048):
                last_file = min(first_file + 2048, corpus.file_count)
                start = first_file * corpus.chunks_per_file
                stop = min(corpus.size, last_file * corpus.chunks_per_file)
                (project / Path(pathname(first_file)).parent).mkdir(parents=True, exist_ok=True)
                file_rows: list[tuple[str, str, str]] = []
                vector_rows: list[tuple[int, str, str, bytes]] = []
                chunk_rows: list[tuple[str, int, int, int, int, int]] = []
                for index in range(first_file, last_file):
                    path = pathname(index)
                    offset = 0
                    parts = []
                    for line, row in enumerate(corpus.file_rows(index), 1):
                        part = corpus.chunk(row)
                        vector_rows.append((row + 1, sha(part), part, corpus.vectors[row].tobytes()))
                        end = offset + len(part)
                        chunk_rows.append((path, row + 1, offset, end, line, line))
                        parts.append(part)
                        offset = end
                    text = "".join(parts)
                    (project / path).write_bytes(text.encode())
                    file_rows.append((path, sha(text), f"line-v1/{CHUNK_CHARS}"))
                db.executemany("INSERT INTO files VALUES(?,?,?)", file_rows)
                db.executemany("INSERT INTO embeddings VALUES(?,?,?,?)", vector_rows)
                db.executemany("INSERT INTO chunks VALUES(?,?,?,?,?,?)", chunk_rows)
                db.execute(
                    "INSERT INTO vectors(rowid,vector) SELECT id,vector FROM embeddings WHERE id>? AND id<=?",
                    (start, stop),
                )
        db.execute("PRAGMA optimize")


class Provider(ThreadingHTTPServer):
    request_queue_size = 128

    def __init__(self, corpus: Corpus, document_delay_ms: float, port: int) -> None:
        self.corpus = corpus
        self.document_delay = document_delay_ms / 1000
        self.responses = [self.encode(row) for row in corpus.queries]
        self.counts: Counter[str] = Counter()
        self.lock = Lock()
        super().__init__(("127.0.0.1", port), Handler)

    @property
    def endpoint(self) -> str:
        return f"http://127.0.0.1:{self.server_port}/embeddings"

    @staticmethod
    def encode(row: NDArray[np.float32]) -> bytes:
        return json.dumps(row.tolist(), separators=(",", ":"), allow_nan=False).encode()

    def lookup(self, text: str, query: bool) -> bytes:
        if query:
            return self.responses[int(text.split()[-1])]
        _, item, _, revision = text.split()
        row = (int(item) + int(revision) * 991) % self.corpus.size
        return self.encode(self.corpus.vectors[row])


class Handler(BaseHTTPRequestHandler):
    protocol_version = "HTTP/1.1"

    def setup(self) -> None:
        self.request.setsockopt(socket.IPPROTO_TCP, socket.TCP_NODELAY, 1)
        super().setup()

    def log_message(self, format: str, *args: object) -> None:
        pass

    def do_POST(self) -> None:
        server = cast(Provider, self.server)
        length = self.headers.get("Content-Length")
        request = parse(self.rfile.read(int(length)) if length is not None else receive_chunks(self.rfile))
        query = request["input_type"] == "query"
        items = cast(list[str], request["input"])
        with server.lock:
            server.counts["query_inputs" if query else "document_inputs"] += len(items)
        if not query and server.document_delay:
            time.sleep(server.document_delay)
        try:
            rows = [
                b'{"index":' + str(index).encode() + b',"embedding":' + server.lookup(text, query) + b"}"
                for index, text in enumerate(items)
            ]
        except (ValueError, IndexError):
            self.send_error(400, "Invalid benchmark vector identifier")
            return
        response = b'{"data":[' + b",".join(rows) + b"]}"
        self.send_response(200)
        self.send_header("Content-Type", "application/json")
        self.send_header("Content-Length", str(len(response)))
        self.end_headers()
        self.wfile.write(response)


@contextmanager
def replay_provider(corpus: Corpus, document_delay_ms: float, port: int) -> Iterator[Provider]:
    with Provider(corpus, document_delay_ms, port) as provider:
        thread = Thread(target=provider.serve_forever)
        thread.start()
        try:
            yield provider
        finally:
            provider.shutdown()
            thread.join()


def config(endpoint: str, dimensions: int, case: Case, reader_parallelism: int) -> str:
    hints = "\n".join(f"{key} = {value}" for key, value in case.hints.items())
    return f"""
[daemon]
idle_seconds = 0

[embedding]
provider = "voyage"
model = "{MODEL}"
dimensions = {dimensions}
endpoint = "{endpoint}"
key_env = "MVEC_BENCHMARK_UNUSED_KEY"
query_cache_entries = 0

[search]
mode = "{case.algorithm}"
consistency = "{case.consistency}"
reader_parallelism = {reader_parallelism}
{hints}

[index]
chunk_chars = {CHUNK_CHARS}
reconcile_seconds = 86400
exclude = ["*.pending"]
"""


def exchange(project: Path, request: Json) -> Json:
    with socket.socket(socket.AF_UNIX) as conn:
        conn.settimeout(TIMEOUT)
        conn.connect(str(project / ".mvec/mvec.sock"))
        conn.sendall(json.dumps(request).encode() + b"\n")
        with conn.makefile("rb") as source:
            reply = parse(source.readline())
    if not reply.get("ok"):
        raise RuntimeError(f"mvec rejected {request['method']}: {reply}")
    return object_from(reply["result"])


@contextmanager
def daemon(case: Case, project: Path, traces: Path | None, log: Path) -> Iterator[subprocess.Popen[bytes]]:
    env = os.environ.copy()
    env.pop("MVEC_TELEMETRY_DIR", None)
    if traces is not None:
        traces.mkdir()
        env["MVEC_TELEMETRY_DIR"] = str(traces.resolve())
    with log.open("wb") as stream:
        process = subprocess.Popen(
            [case.binary, "serve", "--project", project], cwd=project, env=env, stdout=stream, stderr=stream
        )
        try:
            deadline = time.monotonic() + 30
            while not (project / ".mvec/mvec.sock").exists():
                if process.poll() is not None or time.monotonic() > deadline:
                    raise RuntimeError(f"mvec did not start; see {log}")
                time.sleep(0.005)
            yield process
        finally:
            if process.poll() is None:
                process.send_signal(signal.SIGTERM)
                try:
                    process.wait(timeout=20)
                except subprocess.TimeoutExpired:
                    process.kill()
                    process.wait()
                    raise


def percentile(values: list[float], rank: float) -> float:
    return sorted(values)[math.ceil(rank * len(values)) - 1]


def distribution(values: list[float]) -> Json:
    if not values:
        return {}
    return {
        "p50": statistics.median(values),
        "p95": percentile(values, 0.95),
        "p99": percentile(values, 0.99),
        "max": max(values),
    }


@dataclass(frozen=True)
class OperatingPoint:
    algorithm: str
    hnsw_effort: int | None
    storage_policy: str
    storage_tier: int | None
    reader_limit: int | None


def int_field(data: Json, key: str) -> int | None:
    value = data.get(key)
    return value if isinstance(value, int) else None


def trace_events(path: Path, ids: set[str]) -> Iterator[Json]:
    for file in path.glob("*.jsonl"):
        for line in file.read_bytes().splitlines():
            event = parse(line)
            if event["event"] == "daemon" and event.get("request_id") in ids:
                yield event


def read_traces(path: Path | None, ids: set[str]) -> Json:
    if path is None:
        return {}
    phases: dict[str, list[float]] = {}
    chosen: Counter[str] = Counter()
    storage: Counter[str] = Counter()
    hnsw_efforts: Counter[int] = Counter()
    reader_limits: Counter[int] = Counter()
    readers_active: Counter[int] = Counter()
    mmap_bytes: Counter[int] = Counter()
    points: dict[OperatingPoint, list[float]] = {}
    diagnostics: dict[str, list[float]] = {}
    for event in trace_events(path, ids):
        algorithm = str(event.get("search_algorithm", "not_reported"))
        policy = str(event.get("storage_policy", "not_reported"))
        tier = int_field(event, "storage_tier")
        counts = object_from(event.get("counts", {}))
        effort = int_field(counts, "hnsw_ef") if algorithm == "hnsw" else None
        limit = int_field(counts, "storage_reader_limit")
        chosen[algorithm] += 1
        storage[f"{policy}/{tier if tier is not None else '-'}"] += 1
        if effort is not None:
            hnsw_efforts[effort] += 1
        if limit is not None:
            reader_limits[limit] += 1
        if (active := int_field(counts, "storage_readers_active")) is not None:
            readers_active[active] += 1
        if (mapped := int_field(counts, "storage_mmap_bytes")) is not None:
            mmap_bytes[mapped] += 1
        for key in (
            "hnsw_overlay_ids",
            "hnsw_overlay_uncovered",
            "hnsw_unavailable",
            "hnsw_fallback_exact",
            "storage_refresh_budget_us",
            "storage_fresh_attempt",
            "storage_fresh_deadline_expired",
            "storage_pending_age_at_snapshot_us",
        ):
            if (diagnostic := int_field(counts, key)) is not None:
                diagnostics.setdefault(key, []).append(diagnostic)
        point = OperatingPoint(algorithm, effort, policy, tier, limit)
        points.setdefault(point, []).append(float(cast(int, event["duration_us"])) / 1000)
        for key, value in object_from(event.get("phases_us", {})).items():
            phases.setdefault(key, []).append(float(cast(int, value)) / 1000)
    return {
        "phases_ms": {key: distribution(values) for key, values in sorted(phases.items())},
        "reported_algorithms": dict(chosen),
        "reported_hnsw_efforts": dict(hnsw_efforts),
        "reported_storage_tiers": dict(storage),
        "reported_reader_limits": dict(reader_limits),
        "reported_readers_active": dict(readers_active),
        "reported_mmap_bytes": dict(mmap_bytes),
        "reported_diagnostics": {
            key: {"requests": len(values), "sum": sum(values), **distribution(values)}
            for key, values in diagnostics.items()
        },
        "reported_operating_points": [
            {
                "algorithm": point.algorithm,
                "hnsw_effort": point.hnsw_effort,
                "storage_policy": point.storage_policy,
                "storage_tier": point.storage_tier,
                "reader_limit": point.reader_limit,
                "requests": len(values),
                "daemon_latency_ms": distribution(values),
            }
            for point, values in sorted(points.items(), key=lambda entry: -len(entry[1]))
        ],
    }


def proc_stats(pid: int) -> Json:
    status = Path(f"/proc/{pid}/status").read_text().splitlines()
    result: Json = {}
    for line in status:
        name, _, value = line.partition(":")
        if name in {"VmRSS", "VmHWM", "RssAnon", "RssFile"}:
            result[name] = int(value.split()[0]) * 1024
    return result


@dataclass
class Response:
    elapsed_ms: float
    recall: float
    results: int
    mode: str
    file_ids: list[int]
    started_ns: int
    released_ns: int
    file_revisions: dict[int, int]


def sample(
    project: Path,
    index: int,
    request_id: str,
    labels: set[int],
    top_k: int,
    with_text: bool,
    mode: str | None = None,
    consistency: str | None = None,
) -> Response:
    request: Json = {
        "method": "search",
        "query": f"query {index}",
        "request_id": request_id,
        "top_k": top_k,
        "locations_only": not with_text,
    }
    if mode is not None:
        request["mode"] = mode
    if consistency is not None:
        request["consistency"] = consistency
    started = time.perf_counter_ns()
    body = exchange(project, request)
    released = time.perf_counter_ns()
    elapsed = (released - started) / 1e6
    ranked = hits(body)
    file_ids = [index_from_path(str(hit["path"])) for hit in ranked]
    rows = set(file_ids)
    revisions: dict[int, int] = {}
    if with_text:
        for row, hit in zip(file_ids, ranked, strict=True):
            chunk = hit.get("chunk")
            if isinstance(chunk, str):
                words = chunk.split()
                if len(words) >= 4 and words[0] == "vector" and words[2] == "revision" and words[3].isdigit():
                    revisions[row] = int(words[3])
    return Response(
        elapsed, len(rows & labels) / len(labels), len(rows), str(body["mode"]), file_ids, started, released, revisions
    )


def trace_id(phase: int, index: int) -> str:
    return f"{phase:08x}{index:024x}"


def copy_graph(source: Path, destination: Path) -> bool:
    graph, stamp = source / "hnsw.graph", source / "hnsw.graph.stamp"
    if not graph.is_file() or not stamp.is_file():
        return False
    destination.mkdir(parents=True, exist_ok=True)
    shutil.copyfile(graph, destination / graph.name)
    shutil.copyfile(stamp, destination / stamp.name)
    return True


def wait_status(project: Path, process: subprocess.Popen[bytes]) -> Json:
    deadline = time.monotonic() + 10
    while True:
        try:
            return exchange(project, {"method": "status"})
        except (ConnectionRefusedError, FileNotFoundError):
            if process.poll() is not None or time.monotonic() >= deadline:
                raise
            time.sleep(0.005)


def run_case(
    case: Case,
    project: Path,
    checkpoint: Path,
    corpus: Corpus,
    provider: Provider,
    args: argparse.Namespace,
    output: Path,
    graph_cache: Path | None,
) -> tuple[Json, list[list[int]]]:
    state = project / ".mvec"
    shutil.rmtree(state, ignore_errors=True)
    state.mkdir()
    target = state / "index.db"
    shutil.copyfile(checkpoint, target)
    copied_checkpoint = graph_cache is not None and copy_graph(graph_cache, state)
    with closing(sqlite3.connect(target)) as db, db:
        db.execute(
            "UPDATE metadata SET value=? WHERE key='space'", (fingerprint_url(provider.endpoint, corpus.dimensions),)
        )
    (state / "config.toml").write_text(config(provider.endpoint, corpus.dimensions, case, args.readers))
    traces = output / f"{case.name}-traces" if args.telemetry else None
    before = provider.counts.copy()
    launch = time.perf_counter_ns()
    cold: Response
    with daemon(case, project, traces, output / f"{case.name}.log") as process:
        status = wait_status(project, process)
        require(status["vectors"] == corpus.size, "Daemon unexpectedly reset the fixed checkpoint")
        ready_ms = (time.perf_counter_ns() - launch) / 1e6
        cold = sample(project, 0, trace_id(0, 0), corpus.labels[0], args.top_k, args.with_text)
        deadline = time.monotonic() + args.warmup_seconds
        latest = time.monotonic() + max(args.warmup_limit_seconds, args.warmup_seconds)
        warmed = 0
        ready_streak = 0
        warm_modes: Counter[str] = Counter()
        warmed_at = time.monotonic()
        first_mode_ms: dict[str, float] = {}
        while (
            warmed < args.warmup
            or time.monotonic() < deadline
            or (case.ready_modes and ready_streak < 8 and time.monotonic() < latest)
        ):
            index = 1 + warmed % max(1, args.warmup)
            warm = sample(project, index, trace_id(1, warmed), corpus.labels[index], args.top_k, args.with_text)
            first_mode_ms.setdefault(warm.mode, (time.monotonic() - warmed_at) * 1000)
            warm_modes[warm.mode] += 1
            ready_streak = ready_streak + 1 if warm.mode in case.ready_modes else 0
            warmed += 1
        offset = args.warmup + 1
        ids = {trace_id(2, index) for index in range(offset, offset + args.queries)}

        def one(index: int) -> Response:
            return sample(project, index, trace_id(2, index), corpus.labels[index], args.top_k, args.with_text)

        started = time.perf_counter_ns()
        with ThreadPoolExecutor(max_workers=args.concurrency) as pool:
            responses = list(pool.map(one, range(offset, offset + args.queries)))
        seconds = (time.perf_counter_ns() - started) / 1e9
        resources = proc_stats(process.pid)
        require(
            provider.counts["document_inputs"] == before["document_inputs"],
            "Standalone query benchmark must not re-embed unchanged corpus documents",
        )
        saved_checkpoint = False
        checkpoint_ms: float | None = None
        if (
            graph_cache is not None
            and not copied_checkpoint
            and (warm_modes["hnsw"] or any(r.mode == "hnsw" for r in responses))
        ):
            wait_started = time.monotonic()
            while time.monotonic() - wait_started < 15:
                # The worker publishes the derivative asynchronously. Wait for
                # the completed identity stamp before admitting mixed edits.
                if copy_graph(state, graph_cache):
                    saved_checkpoint = True
                    checkpoint_ms = (time.monotonic() - wait_started) * 1000
                    break
                time.sleep(0.025)
        mixed = mixed_replay(project, process, corpus, args) if args.edits else {}
        if mixed:
            mixed.update(read_traces(traces, {trace_id(3, index) for index in range(offset, offset + args.queries)}))
    return {
        "binary": str(case.binary),
        "configured_algorithm": case.algorithm,
        "configured_consistency": case.consistency,
        "hints": case.hints,
        "daemon_ready_ms": ready_ms,
        "first_query_ms": cold.elapsed_ms,
        "first_query_mode": cold.mode,
        "warmup_modes": dict(warm_modes),
        "warmup_first_mode_ms": first_mode_ms,
        "warmup_target_reached": ready_streak >= 8 if case.ready_modes else None,
        "warmup_expected_modes": sorted(case.ready_modes),
        "provided_hnsw_checkpoint": copied_checkpoint,
        "exported_hnsw_checkpoint": saved_checkpoint,
        "wait_to_export_checkpoint_ms": checkpoint_ms,
        "responses_per_second": len(responses) / seconds,
        "mean_recall": statistics.mean(r.recall for r in responses),
        "p05_recall": percentile([r.recall for r in responses], 0.05),
        "underfilled": sum(r.results < args.top_k for r in responses),
        "latency_ms": distribution([r.elapsed_ms for r in responses]),
        "modes": dict(Counter(r.mode for r in responses)),
        "resources_bytes": resources,
        "provider_inputs": dict(provider.counts - before),
        "mixed": mixed,
        **read_traces(traces, ids),
    }, [r.file_ids for r in responses]


@dataclass(frozen=True)
class FileWrite:
    path: str
    rename_started_ns: int
    rename_finished_ns: int
    elapsed_ms: float


def current_hashes(db: sqlite3.Connection, paths: tuple[str, ...]) -> dict[str, str]:
    # One indexed lookup statement observes one SQLite snapshot, even during batch commits.
    return dict(
        db.execute(
            "SELECT files.path, files.hash FROM json_each(?) AS watched CROSS JOIN files ON files.path=watched.value",
            (json.dumps(paths),),
        )
    )


@dataclass
class PublicationObserver:
    expected: dict[str, str]
    interval_ms: float
    first_present: dict[str, int] = field(default_factory=dict)
    last_absent: dict[str, int] = field(default_factory=dict)
    sample_ms: list[float] = field(default_factory=list)
    busy_samples: int = 0

    def run(self, database_uri: str, stopped: Event) -> None:
        paths = tuple(self.expected)
        with closing(sqlite3.connect(database_uri, uri=True, timeout=0.05)) as db:
            while True:
                stopping = stopped.is_set()
                started = time.perf_counter_ns()
                try:
                    found = current_hashes(db, paths)
                except sqlite3.OperationalError as exc:
                    if getattr(exc, "sqlite_errorcode", 0) & 255 not in {sqlite3.SQLITE_BUSY, sqlite3.SQLITE_LOCKED}:
                        raise
                    self.busy_samples += 1
                else:
                    finished = time.perf_counter_ns()
                    self.sample_ms.append((finished - started) / 1e6)
                    for path, digest in self.expected.items():
                        if found.get(path) == digest:
                            self.first_present.setdefault(path, finished)
                        elif path not in self.first_present:
                            self.last_absent[path] = started
                if stopping or len(self.first_present) == len(self.expected):
                    return
                stopped.wait(self.interval_ms / 1000)

    def pending_bounds(self, time_ns: int, writes: list[FileWrite]) -> tuple[int, int]:
        # A committed hash observed at snapshot time is known by the end of that sample;
        # a missing hash is known to have been missing at least until the sample started.
        lower = sum(w.rename_finished_ns <= time_ns <= self.last_absent.get(w.path, -1) for w in writes)
        upper = sum(w.rename_started_ns <= time_ns < self.first_present.get(w.path, math.inf) for w in writes)
        return lower, upper

    def report(self, epoch_ns: int, offset: int, writes: list[FileWrite], responses: list[Response]) -> Json:
        def relative(value: int) -> float:
            return (value - epoch_ns) / 1e6

        commands = []
        at_start: list[float] = []
        at_reply: list[float] = []
        reply_max: list[float] = []
        watched = {index_from_path(w.path): w for w in writes}
        returned_versions: Counter[int] = Counter()
        returned_older_after_known_commit = 0
        for index, response in enumerate(responses, offset):
            start_low, start_high = self.pending_bounds(response.started_ns, writes)
            reply_low, reply_high = self.pending_bounds(response.released_ns, writes)
            seen = []
            for file, version in response.file_revisions.items():
                if (write := watched.get(file)) is None or write.rename_finished_ns > response.released_ns:
                    continue
                known = self.first_present.get(write.path, math.inf) <= response.started_ns
                returned_versions[version] += 1
                returned_older_after_known_commit += known and version == 0
                seen.append({"path": write.path, "revision": version, "committed_before_query": known})
            commands.append(
                {
                    "request_id": trace_id(3, index),
                    "started_ms": relative(response.started_ns),
                    "reply_ms": relative(response.released_ns),
                    "pending_at_start_bounds": [start_low, start_high],
                    "pending_at_reply_bounds": [reply_low, reply_high],
                    "returned_edited_versions": seen,
                }
            )
            at_start.append(start_low)
            at_reply.append(reply_low)
            reply_max.append(reply_high)
        lower_lags, upper_lags = [], []
        markers = []
        for write in writes:
            absent = max(write.rename_started_ns, self.last_absent.get(write.path, -1))
            present = self.first_present.get(write.path)
            markers.append(
                {
                    "path": write.path,
                    "rename_started_ms": relative(write.rename_started_ns),
                    "rename_finished_ms": relative(write.rename_finished_ns),
                    "committed_after_ms": relative(absent),
                    "committed_by_ms": relative(present) if present is not None else None,
                }
            )
            if present is not None:
                lower_lags.append(max(0, absent - write.rename_finished_ns) / 1e6)
                upper_lags.append(max(0, present - write.rename_started_ns) / 1e6)
        return {
            "interval_ms": self.interval_ms,
            "sample_latency_ms": distribution(self.sample_ms),
            "samples": len(self.sample_ms),
            "busy_samples": self.busy_samples,
            "observed_commits": len(self.first_present),
            "rename_to_commit_lower_ms": distribution(lower_lags),
            "rename_to_commit_upper_ms": distribution(upper_lags),
            "searches_with_definitely_pending_at_start": sum(value > 0 for value in at_start),
            "searches_with_definitely_pending_at_reply": sum(value > 0 for value in at_reply),
            "searches_with_possibly_pending_at_reply": sum(value > 0 for value in reply_max),
            "returned_edited_versions": dict(returned_versions),
            "older_edited_hits_after_known_commit": returned_older_after_known_commit,
            "edit_windows": markers,
            "request_windows": commands,
        }


@contextmanager
def watch_publication(
    database_uri: str, expected: dict[str, str], interval_ms: float
) -> Iterator[PublicationObserver | None]:
    if not interval_ms:
        yield None
        return
    observer = PublicationObserver(expected, interval_ms)
    stopped = Event()
    with ThreadPoolExecutor(max_workers=1) as pool:
        job = pool.submit(observer.run, database_uri, stopped)
        try:
            yield observer
        finally:
            stopped.set()
            job.result()


def write_files(project: Path, corpus: Corpus, touched: list[int], interval_ms: float) -> list[FileWrite]:
    writes = []
    start = time.monotonic()
    for index, row in enumerate(touched):
        time.sleep(max(0, start + index * interval_ms / 1000 - time.monotonic()))
        started = time.perf_counter_ns()
        name = pathname(row)
        path = project / name
        pending = path.with_suffix(".pending")
        pending.write_bytes(corpus.file_content(row, 1).encode())
        rename_started = time.perf_counter_ns()
        pending.replace(path)
        finished = time.perf_counter_ns()
        writes.append(FileWrite(name, rename_started, finished, (finished - started) / 1e6))
    return writes


def drain_edits(
    project: Path, corpus: Corpus, args: argparse.Namespace, database_uri: str, expected: dict[str, str]
) -> Json:

    started = time.perf_counter_ns()
    # Strong verification after the mixed run: a fresh read waits until the replacement
    # hashes are reflected in the committed SQLite snapshot. Open only read connections.
    fresh = sample(
        project, 0, trace_id(4, 0), corpus.labels[0], args.top_k, args.with_text, mode="exact", consistency="fresh"
    )
    until = time.monotonic() + 10
    with closing(sqlite3.connect(database_uri, uri=True)) as db:
        retry = 0
        while current_hashes(db, tuple(expected)) != expected:
            require(time.monotonic() < until, "fresh did not publish every scheduled modification")
            time.sleep(0.01)
            retry += 1
            sample(
                project,
                0,
                trace_id(4, retry),
                corpus.labels[0],
                args.top_k,
                args.with_text,
                mode="exact",
                consistency="fresh",
            )
    return {"final_fresh_ms": fresh.elapsed_ms, "verified_drain_ms": (time.perf_counter_ns() - started) / 1e6}


def post_drain_recall(project: Path, corpus: Corpus, args: argparse.Namespace) -> Json:
    count = args.post_drain_recall_queries
    if not count:
        return {}
    offset = args.warmup + 1
    indices = sorted(map(int, np.random.default_rng(args.seed + 9).choice(args.queries, size=count, replace=False)))

    def query(index: int, exact: bool) -> Response:
        return sample(
            project,
            offset + index,
            trace_id(6 if exact else 5, offset + index),
            corpus.labels[offset + index],
            args.top_k,
            args.with_text,
            mode="exact" if exact else None,
            consistency="snapshot" if exact else None,
        )

    with ThreadPoolExecutor(max_workers=args.concurrency) as pool:
        candidate = list(pool.map(lambda index: query(index, False), indices))
        exact = list(pool.map(lambda index: query(index, True), indices))
    recalls = [len(set(a.file_ids) & set(b.file_ids)) / len(b.file_ids) for a, b in zip(candidate, exact, strict=True)]
    return {
        "queries": count,
        "mean_recall_vs_exact": statistics.mean(recalls),
        "p05_recall_vs_exact": percentile(recalls, 0.05),
        "observed_algorithms": dict(Counter(r.mode for r in candidate)),
    }


def edited_files(corpus: Corpus, args: argparse.Namespace) -> list[int]:
    touched = list(
        map(int, np.random.default_rng(args.seed + 8).choice(corpus.file_count, size=args.edits, replace=False))
    )
    if not args.ranked_edits:
        return touched
    offset = args.warmup + 1
    occurrence = Counter(row for label in corpus.labels[offset : offset + args.queries] for row in label)
    priority = sorted(occurrence, key=lambda row: (-occurrence[row], row))
    return list(dict.fromkeys([*priority, *touched]))[: args.edits]


def mixed_replay(project: Path, process: subprocess.Popen[bytes], corpus: Corpus, args: argparse.Namespace) -> Json:
    touched = edited_files(corpus, args)
    expected = {pathname(row): sha(corpus.file_content(row, 1)) for row in touched}
    database_uri = (project / ".mvec/index.db").as_uri() + "?mode=ro"
    offset = args.warmup + 1

    def one(index: int) -> Response:
        return sample(project, index, trace_id(3, index), corpus.labels[index], args.top_k, args.with_text)

    with watch_publication(database_uri, expected, args.publication_interval_ms) as observer:
        started_ns = time.perf_counter_ns()
        with ThreadPoolExecutor(max_workers=args.concurrency + 1) as pool:
            writer = pool.submit(write_files, project, corpus, touched, args.edit_interval_ms)
            responses = list(pool.map(one, range(offset, offset + args.queries)))
            reader_seconds = (time.perf_counter_ns() - started_ns) / 1e9
            writes = writer.result()
        drain = drain_edits(project, corpus, args, database_uri, expected)

    publication = observer.report(started_ns, offset, writes, responses) if observer is not None else {}
    resources = proc_stats(process.pid)
    return {
        "edits": args.edits,
        "edit_interval_ms": args.edit_interval_ms,
        "query_latency_ms": distribution([r.elapsed_ms for r in responses]),
        "responses_throughput": len(responses) / reader_seconds,
        "modes": dict(Counter(r.mode for r in responses)),
        "ranked_file_ids": [r.file_ids for r in responses],
        "queries_finishing_within_write_schedule": sum(
            r.released_ns - started_ns <= args.edit_interval_ms * (args.edits - 1) * 1e6 for r in responses
        ),
        "queries_finishing_before_last_rename": sum(r.released_ns <= writes[-1].rename_finished_ns for r in responses),
        "file_write_ms": distribution([write.elapsed_ms for write in writes]),
        **drain,
        "resources_bytes": resources,
        "publication_observer": publication,
        "post_drain_recall": post_drain_recall(project, corpus, args),
    }


def arguments() -> argparse.Namespace:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--dataset", type=Path, required=True, help="Local angular ANN-Benchmarks HDF5 file")
    parser.add_argument("--extension", type=Path, required=True, help="Vec1 .so for fixture import")
    parser.add_argument("--case", action="append", required=True, metavar="NAME,BINARY,ALGORITHM,CONSISTENCY")
    parser.add_argument(
        "--hint",
        action="append",
        default=[],
        metavar="CASE:KEY=VALUE",
        help="Set a numeric [search] tuning option for one case",
    )
    parser.add_argument("--reference", help="Case with explicit exact ranking used for file-level recall")
    parser.add_argument("--minimum-recall", type=float, help="Optional mean file recall floor")
    parser.add_argument("--minimum-p05-recall", type=float, help="Optional per-query recall p05 floor")
    parser.add_argument("--speedup-target", type=float, default=20, help="Report independently for p50 and throughput")
    parser.add_argument(
        "--warmup-until",
        action="append",
        default=[],
        metavar="CASE:MODE[,MODE]",
        help="After normal warmup, wait for eight consecutive replies using a listed mode",
    )
    parser.add_argument(
        "--warmup-limit-seconds",
        type=float,
        default=600,
        help="Report unmet mode stabilization after this time and continue measuring",
    )
    parser.add_argument("--output", type=Path, required=True, help="Fresh report directory")
    parser.add_argument("--size", type=int, default=0, help="0 uses every training row")
    parser.add_argument("--chunks-per-file", type=int, default=1, help="Group adjacent public rows into fixture paths")
    parser.add_argument("--queries", type=int, default=128)
    parser.add_argument("--warmup", type=int, default=16)
    parser.add_argument(
        "--warmup-seconds",
        type=float,
        default=0,
        help="Also run the warmup ring for at least this long; report mode transitions",
    )
    parser.add_argument("--seed", type=int, default=42)
    parser.add_argument("--top-k", type=int, default=10)
    parser.add_argument("--concurrency", type=int, default=4)
    parser.add_argument("--readers", type=int, default=4)
    parser.add_argument("--edits", type=int, default=0, help="Repeat the query stream alongside confirmed file edits")
    parser.add_argument("--edit-interval-ms", type=float, default=5)
    parser.add_argument("--document-delay-ms", type=float, default=0)
    parser.add_argument(
        "--ranked-edits", action="store_true", help="Target frequently returned paths in a separate control"
    )
    parser.add_argument(
        "--publication-interval-ms", type=float, default=0, help="Poll edited SQLite file hashes on a separate reader"
    )
    parser.add_argument(
        "--post-drain-recall-queries", type=int, default=0, help="Compare a held-out query subset to exact after edits"
    )
    parser.add_argument(
        "--provider-port",
        type=int,
        default=0,
        help="Fix the loopback endpoint for checkpoint reuse across separate runs",
    )
    parser.add_argument("--telemetry", action="store_true", help="Record daemon phase timing on the measured run")
    parser.add_argument("--with-text", action="store_true")
    parser.add_argument(
        "--fixture-cache", type=Path, help="Exclusive reusable workspace directory for a securely copied checkpoint"
    )
    parser.add_argument(
        "--reuse-hnsw-checkpoint",
        action="store_true",
        help="Carry a validated graph from the first graph build to later compatible cases",
    )
    parser.add_argument(
        "--graph-origin",
        help="Reuse the graph cache keyed by this previous executable to hold topology constant",
    )
    args = parser.parse_args()
    if min(args.queries, args.concurrency) < 1 or not 1 <= args.top_k <= 100:
        parser.error("Require positive queries and concurrency, and top-k in 1–100")
    if not 1 <= args.chunks_per_file <= 64:
        parser.error("--chunks-per-file must be between 1 and 64")
    if (
        min(
            args.warmup,
            args.size,
            args.edits,
            args.document_delay_ms,
            args.edit_interval_ms,
            args.warmup_seconds,
            args.warmup_limit_seconds,
            args.publication_interval_ms,
            args.post_drain_recall_queries,
        )
        < 0
    ):
        parser.error("Workload sizes and delays must be nonnegative")
    if not math.isfinite(args.publication_interval_ms) or args.post_drain_recall_queries > args.queries:
        parser.error("Require a finite observer interval and a post-drain subset no larger than the query workload")
    if (args.warmup_seconds or args.warmup_until) and not args.warmup:
        parser.error("Time-based or mode-based stabilization needs nonempty --warmup")
    if not 0 <= args.readers <= 32:
        parser.error("Configured readers must be in 0–32")
    if not 0 <= args.provider_port <= 65535:
        parser.error("--provider-port must be in 0–65535")
    if args.graph_origin is not None and not (args.reuse_hnsw_checkpoint and args.fixture_cache and args.provider_port):
        parser.error("--graph-origin requires checkpoint reuse, a fixture cache and a fixed provider port")
    if any(floor is not None and not 0 <= floor <= 1 for floor in (args.minimum_recall, args.minimum_p05_recall)):
        parser.error("Recall must be in 0–1")
    if not math.isfinite(args.speedup_target) or args.speedup_target <= 0:
        parser.error("Speedup target must be positive and finite")
    try:
        cases = []
        for value in args.case:
            name, binary, algorithm, consistency = value.split(",")
            if not name or Path(name).name != name or name in {".", ".."}:
                raise ValueError("Case name must be a single path component")
            if algorithm not in {"exact", "ann", "hnsw", "auto"} or consistency not in {"fresh", "snapshot", "auto"}:
                raise ValueError(f"Unknown strategy in {value}")
            cases.append(Case(name, Path(binary).resolve(strict=True), algorithm, consistency, {}, set()))
        if len({case.name for case in cases}) != len(cases):
            raise ValueError("Case names must be distinct")
        known = {case.name: case for case in cases}
        if args.reference is not None and (args.reference not in known or known[args.reference].algorithm != "exact"):
            raise ValueError("--reference must name a case with explicit exact ranking")
        for item in args.hint:
            owner, assignment = item.split(":", 1)
            key, raw = assignment.split("=", 1)
            if owner not in known or key not in {"probe", "candidates", "mmap_bytes", "train_min_vectors", "hnsw_ef"}:
                raise ValueError(f"Unknown hint owner or setting in {item}")
            value = float(raw) if key == "probe" else int(raw)
            if isinstance(value, float) and not math.isfinite(value):
                raise ValueError(f"Hint must be finite in {item}")
            known[owner].hints[key] = value
        for item in args.warmup_until:
            owner, modes = item.split(":", 1)
            targets = set(modes.split(","))
            if owner not in known or not targets.issubset({"exact", "ann", "hnsw"}):
                raise ValueError(f"Unknown stabilization case or algorithm in {item}")
            known[owner].ready_modes.update(targets)
    except (ValueError, OSError) as exc:
        parser.error(str(exc))
    args.cases = cases
    return args


@contextmanager
def locked_fixture(cache: Path | None, key: str) -> Iterator[Path]:
    if cache is None:
        with tempfile.TemporaryDirectory(prefix="dy", dir=ROOT / ".temp") as temp:
            yield Path(temp)
        return
    directory = cache.resolve() / key
    directory.mkdir(parents=True, exist_ok=True)
    with (directory / "fixture.lock").open("a") as lock:
        fcntl.flock(lock, fcntl.LOCK_EX)
        yield directory


def report_comparisons(
    results: dict[str, Json], ranks: dict[str, list[list[int]]], args: argparse.Namespace
) -> dict[str, Json]:
    if args.reference not in ranks:
        return {}
    exact = ranks[args.reference]
    reference = results[args.reference]
    base_p50 = cast(float, object_from(reference["latency_ms"])["p50"])
    base_rate = cast(float, reference["responses_per_second"])
    comparisons: dict[str, Json] = {}
    objectives: dict[str, tuple[float, ...]] = {}
    for name, actual in ranks.items():
        recall = [
            len(set(expected) & set(found)) / len(expected) if expected else float(not found)
            for expected, found in zip(exact, actual, strict=True)
        ]
        result = results[name]
        mean = statistics.mean(recall)
        p05 = percentile(recall, 0.05)
        result["mean_recall_vs_exact"] = mean
        result["p05_recall_vs_exact"] = p05
        latency_speedup = base_p50 / cast(float, object_from(result["latency_ms"])["p50"])
        qps_speedup = cast(float, result["responses_per_second"]) / base_rate
        comparison: Json = {
            "latency_speedup": latency_speedup,
            "throughput_speedup": qps_speedup,
            "latency_target_met": latency_speedup >= args.speedup_target,
            "throughput_target_met": qps_speedup >= args.speedup_target,
        }
        if args.minimum_recall is not None or args.minimum_p05_recall is not None:
            comparison["meets_recall_floors"] = mean >= (args.minimum_recall or 0) and p05 >= (
                args.minimum_p05_recall or 0
            )
        comparisons[name] = comparison
        objectives[name] = (latency_speedup, qps_speedup, mean, p05, -cast(int, result["underfilled"]))
    for name, point in objectives.items():
        dominators = [
            other
            for other, candidate in objectives.items()
            if candidate != point and all(a >= b for a, b in zip(candidate, point, strict=True))
        ]
        comparisons[name]["pareto_frontier"] = not dominators
        comparisons[name]["dominated_by"] = dominators
    return comparisons


def main() -> None:
    args = arguments()
    out = args.output.resolve()
    out.mkdir(parents=True)
    corpus = load_corpus(
        args.dataset,
        args.size,
        args.queries + args.warmup + 1,
        args.top_k,
        args.seed,
        args.chunks_per_file,
    )
    digest = hashlib.file_digest
    with args.dataset.open("rb") as file:
        dataset_sha = digest(file, "sha256").hexdigest()
    cases: list[Case] = args.cases
    require(args.edits <= corpus.file_count, "Cannot edit more paths than exist in the fixture")
    results: dict[str, Json] = {}
    ranks: dict[str, list[list[int]]] = {}
    extension = args.extension.resolve(strict=True)
    with extension.open("rb") as file:
        extension_sha = digest(file, "sha256").hexdigest()
    seed_tag = "flat-seed-v1" if corpus.chunks_per_file == 1 else f"flat-seed-v1/group/{corpus.chunks_per_file}"
    fixture_key = sha(f"{dataset_sha}|{extension_sha}|{corpus.size}|{seed_tag}")[:12]
    origin_digest = None
    if args.graph_origin is not None:
        with Path(args.graph_origin).resolve(strict=True).open("rb") as file:
            origin_digest = digest(file, "sha256").hexdigest()
    with (
        locked_fixture(args.fixture_cache, fixture_key) as scratch,
        replay_provider(
            corpus,
            args.document_delay_ms,
            args.provider_port,
        ) as provider,
    ):
        project = scratch / "project"
        checkpoint = scratch / "flat.db"
        seeded = time.monotonic()
        if not (scratch / "ready").exists():
            if project.exists():
                shutil.rmtree(project)
            project.mkdir()
            checkpoint.unlink(missing_ok=True)
            seed_checkpoint(checkpoint, extension, project, corpus)
            (scratch / "ready").touch()
        seed_seconds = time.monotonic() - seeded
        for case in cases:
            print(f"{case.name}: {corpus.size:,} real vectors, {corpus.dimensions} dimensions", flush=True)
            graph_cache = None
            if args.reuse_hnsw_checkpoint and case.algorithm in {"hnsw", "auto"}:
                with case.binary.open("rb") as file:
                    binary_digest = digest(file, "sha256").hexdigest()
                graph_cache = (
                    scratch
                    / "graphs"
                    / sha(f"{binary_digest}|{fingerprint_url(provider.endpoint, corpus.dimensions)}")[:16]
                )
                if origin_digest is not None and origin_digest != binary_digest:
                    old_cache = (
                        scratch
                        / "graphs"
                        / sha(f"{origin_digest}|{fingerprint_url(provider.endpoint, corpus.dimensions)}")[:16]
                    )
                    require(copy_graph(old_cache, graph_cache), f"No saved graph checkpoint in {old_cache}")
            try:
                result, ranked = run_case(case, project, checkpoint, corpus, provider, args, out, graph_cache)
            finally:
                if args.edits:
                    for row in edited_files(corpus, args):
                        file = project / pathname(row)
                        file.with_suffix(".pending").unlink(missing_ok=True)
                        file.write_bytes(corpus.file_content(row).encode())
            results[case.name] = result
            ranks[case.name] = ranked
            comparisons = report_comparisons(results, ranks, args)
            print(json.dumps(result), flush=True)
            settings = {
                key: value
                for key, value in vars(args).items()
                if key not in {"cases", "dataset", "output", "extension", "case", "fixture_cache"}
            }
            payload = {
                "schema_version": 1,
                "host": host(),
                "dataset": corpus.source.name,
                "dataset_sha256": dataset_sha,
                "vectors": corpus.size,
                "files": corpus.file_count,
                "dimensions": corpus.dimensions,
                "seed_checkpoint_seconds": seed_seconds,
                "skipped_invalid_vectors": corpus.skipped_vectors,
                "skipped_invalid_queries": corpus.skipped_queries,
                "settings": settings,
                "cases": results,
                "reference_comparisons": comparisons,
            }
            (out / "results.json").write_text(json.dumps(payload, indent=2, sort_keys=True) + "\n")
            (out / "ranked_file_ids.json").write_text(json.dumps(ranks, separators=(",", ":")) + "\n")


if __name__ == "__main__":
    main()
