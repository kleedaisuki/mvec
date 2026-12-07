#!/usr/bin/env python3
"""Measure published mvec binaries through their actual CLI, MCP, and HTTP boundaries."""

from __future__ import annotations

import argparse
import hashlib
import io
import json
import math
import os
import platform
import re
import select
import shutil
import signal
import socket
import sqlite3
import statistics
import struct
import subprocess
import sys
import time
import tomllib
from collections import Counter
from collections.abc import Callable, Iterator, Sequence
from concurrent.futures import ThreadPoolExecutor
from contextlib import ExitStack, contextmanager
from dataclasses import asdict, dataclass, field
from functools import partial
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path
from tempfile import TemporaryDirectory
from threading import Barrier, Lock, Thread
from typing import TypeAlias, cast

Json: TypeAlias = dict[str, object]
Task: TypeAlias = Callable[[], Json]
ROOT = Path(__file__).resolve().parents[1]
TIMEOUT = 240.0
TOKENS = tuple(f"{(n - 127.5) / 127.5:.7f}".encode("ascii") for n in range(256))
QUERY_TAG = re.compile(r"\Afixture (?:exact|ann|flat)\n")
DEFAULT_CASES = (
    "cli_startup", "cold_cli", "reopen_cli", "reopen_after_edits_cli",
    "warm_cli", "warm_mcp_distinct", "warm_mcp_repeat", "warm_mcp_parallel", "pipeline_mcp_distinct",
    "cold_query_mcp_parallel", "edit_then_search", "burst_edits_then_search",
    "large_exact", "large_ann", "large_flat_exact", "compact_cli_top100",
    "compact_mcp_top100", "summary_cache_only", "summary_cache_hit",
)
CASES = (*DEFAULT_CASES, "retired_cache_churn", "agent_session")
TUNABLES = frozenset({
    "embedding.document_parallelism", "embedding.query_cache_entries", "index.retired_cache_bytes",
    "search.probe", "search.candidates", "search.overlap_query",
})


@dataclass(frozen=True)
class Options:
    samples: int
    cold_samples: int
    files: int
    cold_files: int
    dimensions: int
    concurrency: int
    rtt_ms: float
    edit_burst: int
    churn_rounds: int
    churn_sections: int
    cases: frozenset[str]
    telemetry: Path | None


@dataclass(frozen=True)
class Variant:
    label: str
    binary: Path
    settings: dict[str, str] = field(default_factory=dict)


@dataclass
class Sample:
    durations_ms: list[float]
    elapsed_ms: float
    counters: dict[str, int]
    result_digest: str | None


def require(condition: bool, message: str) -> None:
    if not condition:
        raise RuntimeError(message)


def object_from(value: object) -> Json:
    if isinstance(value, dict):
        return cast(Json, value)
    raise RuntimeError(f"Expected JSON object, received {type(value).__name__}")


def parse(text: str | bytes) -> Json:
    return object_from(json.loads(text))


def hits(result: Json) -> list[Json]:
    return [object_from(hit) for hit in cast(list[object], result["hits"])]


def receive_chunks(stream: io.BufferedIOBase) -> bytes:
    chunks: list[bytes] = []
    while size := int(stream.readline().split(b";", 1)[0].strip(), 16):
        chunks.append(stream.read(size))
        stream.read(2)
    while stream.readline().strip():
        pass
    return b"".join(chunks)


class LoopbackProvider(ThreadingHTTPServer):
    request_queue_size = 128

    def __init__(self, rtt_ms: float, key: Callable[[str, str], str] | None = None) -> None:
        super().__init__(("127.0.0.1", 0), EmbeddingHandler)
        self.rtt = rtt_ms / 1000
        self.document_rtt: float | None = None
        self.key = key
        self.lock = Lock()
        self.counters: Counter[str] = Counter()

    def snapshot(self) -> Counter[str]:
        with self.lock:
            return self.counters.copy()

    @property
    def endpoint(self) -> str:
        return f"http://127.0.0.1:{self.server_port}/embeddings"


class EmbeddingHandler(BaseHTTPRequestHandler):
    protocol_version = "HTTP/1.1"

    def setup(self) -> None:
        self.request.setsockopt(socket.IPPROTO_TCP, socket.TCP_NODELAY, 1)
        super().setup()

    def log_message(self, format: str, *args: object) -> None:
        pass

    def do_POST(self) -> None:
        server = cast(LoopbackProvider, self.server)
        length = self.headers.get("Content-Length")
        raw = self.rfile.read(int(length)) if length is not None else receive_chunks(self.rfile)
        request = parse(raw)
        width = cast(int, request.get("dimensions", request.get("output_dimension")))
        inputs = cast(list[str], request["input"])
        kind = "query" if request["input_type"] in ("query", "search_query") else "document"
        texts = (QUERY_TAG.sub("", text) if kind == "query" else text for text in inputs)
        key = server.key
        if key is not None:
            texts = (key(kind, text) for text in texts)
        # Identical strings have identical vectors; unrelated strings have dense, near-orthogonal vectors.
        items = [
            b'{"index":' + str(i).encode("ascii") + b',"embedding":['
            + b",".join(TOKENS[n] for n in hashlib.shake_256(text.encode()).digest(width)) + b"]}"
            for i, text in enumerate(texts)
        ]
        response = b'{"data":[' + b",".join(items) + b"]}"
        with server.lock:
            server.counters[f"{kind}_calls"] += 1
            server.counters[f"{kind}_inputs"] += len(inputs)
            server.counters[f"{kind}_input_bytes"] += sum(len(text.encode()) for text in inputs)
            server.counters[f"{kind}_response_bytes"] += len(response)
        delay = server.document_rtt if kind == "document" and server.document_rtt is not None else server.rtt
        if delay:
            time.sleep(delay)
        try:
            self.send_response(200)
            self.send_header("Content-Type", "application/json")
            self.send_header("Content-Length", str(len(response)))
            self.end_headers()
            self.wfile.write(response)
        except (BrokenPipeError, ConnectionResetError):
            pass


@contextmanager
def provider(
    rtt_ms: float, *, key: Callable[[str, str], str] | None = None
) -> Iterator[LoopbackProvider]:
    with LoopbackProvider(rtt_ms, key) as server:
        handler = Thread(target=server.serve_forever, daemon=True)
        handler.start()
        try:
            yield server
        finally:
            server.shutdown()
            handler.join()


def fixture_text(index: int, revision: int = 0) -> str:
    module = f"Pipeline{index:05}"
    next_module = f"Pipeline{index + 1:05}"
    return f"""namespace Compiler.Modules;

/// <summary>Lower data-flow graph for {module} before scheduling and allocation.</summary>
public sealed class {module}(IrBuilder builder, Diagnostics diagnostics)
{{
    private readonly Dictionary<int, Operand> values = new();
    public void Lower(Graph graph, CancellationToken cancellationToken)
    {{
        foreach (var block in graph.ReversePostOrder())
        {{
            cancellationToken.ThrowIfCancellationRequested();
            foreach (var instruction in block.Instructions)
            {{
                if (instruction.Operand is {{ IsLiteral: true }} operand)
                    values[instruction.Id] = builder.Materialize(operand);
                else
                    diagnostics.Record(instruction);
            }}
            builder.Seal(block);
        }}
        {next_module}.Propagate(graph, values);
    }}
    public static int Revision => {revision};
}}
"""


def produce_corpus(root: Path, size: int, real: dict[str, bytes]) -> None:
    for name, content in real.items():
        path = root / "mvec" / name
        path.parent.mkdir(parents=True, exist_ok=True)
        path.write_bytes(content)
    for i in range(size):
        path = root / fixture_path(i)
        path.parent.mkdir(parents=True, exist_ok=True)
        path.write_text(fixture_text(i), encoding="utf-8")


def fixture_path(index: int) -> str:
    return f"src/module-{index // 80:03}/lowering-{index:05}.cs"


def tracked_snapshot() -> dict[str, bytes]:
    """Use committed code instead of making baselines consume an edited working directory."""
    paths = subprocess.check_output(
        ["git", "-C", str(ROOT), "ls-tree", "-r", "--name-only", "HEAD", "src", "docs", "README.md"],
        text=True,
    ).splitlines()
    return {path: subprocess.check_output(["git", "-C", str(ROOT), "show", f"HEAD:{path}"]) for path in paths}


@dataclass
class Project:
    variant: Variant
    root: Path
    environment: dict[str, str]

    @property
    def state(self) -> Path:
        return self.root / ".mvec"

    @property
    def binary(self) -> Path:
        return self.variant.binary

    def subprocess(self, *args: str) -> subprocess.CompletedProcess[str]:
        return subprocess.run(
            [self.binary, *args], cwd=self.root, env=self.environment,
            text=True, capture_output=True, timeout=TIMEOUT, check=False,
        )

    def run(self, *args: str) -> Json:
        child = self.subprocess(*args)
        require(child.returncode == 0, f"{args[0]} failed: {child.stdout}{child.stderr}")
        result = parse(child.stdout)
        require(result.get("ok") is True, f"Daemon refused {args[0]}: {result}")
        return object_from(result["result"])

    def search(self, query: str, *, mode: str = "exact", top_k: int = 10) -> Json:
        return self.run("search", query, "--mode", mode, "--top-k", str(top_k), "--format", "json")

    def compact_search(self, query: str, top_k: int) -> Json:
        child = self.subprocess("search", query, "--top-k", str(top_k), "--format", "compact")
        require(child.returncode == 0, f"Compact search failed: {child.stdout}{child.stderr}")
        return locations(child.stdout)

    def rewrite(self, index: int, revision: int) -> str:
        path = self.root / fixture_path(index)
        value = fixture_text(index, revision)
        path.write_text(value, encoding="utf-8")
        return value

    def wait_pending(self) -> None:
        deadline = time.monotonic() + 10
        while cast(int, self.run("status")["pending_paths"]) == 0:
            require(time.monotonic() < deadline, "File watcher did not report the fixture edit")
            time.sleep(0.005)

    def pid(self) -> int:
        with socket.socket(socket.AF_UNIX) as peer:
            peer.connect(str(self.state / "mvec.sock"))
            pid, _, _ = struct.unpack("3i", peer.getsockopt(socket.SOL_SOCKET, socket.SO_PEERCRED, 12))
            return cast(int, pid)

    def stop(self) -> None:
        try:
            pid = self.pid()
        except (FileNotFoundError, ConnectionRefusedError):
            return
        try:
            os.kill(pid, signal.SIGTERM)
        except ProcessLookupError:
            return
        deadline = time.monotonic() + 15
        stat = Path(f"/proc/{pid}/stat")
        while stat.exists():
            try:
                if stat.read_text().rsplit(")", 1)[1].split()[0] in ("Z", "X"):
                    return
            except ProcessLookupError:
                return
            except FileNotFoundError:
                return
            if time.monotonic() >= deadline:
                os.kill(pid, signal.SIGKILL)
                raise RuntimeError(f"Daemon {pid} exceeded graceful shutdown limit")
            time.sleep(0.005)

    def footprint(self) -> dict[str, int]:
        result = {
            "index_db_bytes": (self.state / "index.db").stat().st_size,
            "project_file_bytes": sum(
                path.stat().st_size for path in self.root.rglob("*")
                if path.is_file() and ".mvec" not in path.relative_to(self.root).parts
            ),
        }
        for name, role in (("index.db-wal", "wal_bytes"), ("index.db-shm", "shm_bytes")):
            path = self.state / name
            result[role] = path.stat().st_size if path.exists() else 0
        try:
            status = Path(f"/proc/{self.pid()}/status").read_text()
        except (FileNotFoundError, ConnectionRefusedError):
            return result
        for line in status.splitlines():
            name, _, value = line.partition(":")
            if name in ("VmRSS", "VmHWM", "RssAnon"):
                result[{"VmRSS": "daemon_rss_bytes", "VmHWM": "daemon_peak_rss_bytes",
                        "RssAnon": "daemon_anon_rss_bytes"}[name]] = int(value.split()[0]) * 1024
        return result


@contextmanager
def project(variant: Variant, root: Path, server: LoopbackProvider, options: Options,
            size: int, real: dict[str, bytes], *, ann: bool = False) -> Iterator[Project]:
    root.mkdir()
    environment = os.environ.copy()
    environment.pop("MVEC_TELEMETRY_DIR", None)
    environment.pop("OPENROUTER_API_KEY", None)
    environment.pop("VOYAGE_API_KEY", None)
    if options.telemetry is not None:
        directory = options.telemetry / variant.label
        directory.mkdir(parents=True, exist_ok=True)
        environment["MVEC_TELEMETRY_DIR"] = str(directory)
    instance = Project(variant, root, environment)
    output = instance.subprocess("init")
    require(output.returncode == 0, f"mvec init failed: {output.stdout}{output.stderr}")
    config = f"""
[daemon]
idle_seconds = 600
[embedding]
provider = "openrouter"
model = "mongodb/voyage-code-4"
dimensions = {options.dimensions}
route = "voyageai"
endpoint = "{server.endpoint}"
batch_size = 32
[search]
mode = "{'ann' if ann else 'exact'}"
train_min_vectors = {max(16, min(5000, size // 2))}
probe = 0.1
candidates = 4
[index]
reconcile_seconds = 3600
[summary]
enabled = true
model = "fixture"
max_chars = 131072
"""
    for path, value in variant.settings.items():
        section, _, key = path.partition(".")
        header = f"[{section}]"
        config, count = re.subn(rf"(?m)^{re.escape(key)} = .*?$", f"{key} = {value}", config)
        if not count:
            config = config.replace(header, f"{header}\n{key} = {value}", 1)
    (instance.state / "config.toml").write_text(config, encoding="utf-8")
    produce_corpus(root, size, real)
    try:
        yield instance
    finally:
        instance.stop()


class Mcp:
    identifier: int

    def __init__(self, project: Project, *, compact: bool = False) -> None:
        self.identifier = 0
        self.pending_output = bytearray()
        args: list[str | Path] = [project.binary, "mcp"]
        if compact:
            args.extend(["--format", "compact"])
        self.process: subprocess.Popen[bytes] = subprocess.Popen(
            args, cwd=project.root, env=project.environment,
            stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.DEVNULL, bufsize=0,
        )
        try:
            self.send("initialize", {"protocolVersion": "2025-11-25"})
            self.send("notifications/initialized", {}, notify=True)
        except BaseException:
            self.close()
            raise

    def request(self, method: str, params: Json, *, notify: bool = False) -> bytes:
        data: Json = {"jsonrpc": "2.0", "method": method, "params": params}
        if not notify:
            self.identifier += 1
            data["id"] = self.identifier
        return (json.dumps(data, ensure_ascii=False) + "\n").encode()

    def write(self, data: bytes) -> None:
        assert self.process.stdin is not None
        pending = memoryview(data)
        while pending:
            written = os.write(self.process.stdin.fileno(), pending)
            pending = pending[written:]

    def receive(self) -> Json:
        assert self.process.stdout is not None
        deadline = time.monotonic() + TIMEOUT
        while (end := self.pending_output.find(b"\n")) == -1:
            remaining = deadline - time.monotonic()
            require(remaining > 0, "MCP reply timed out")
            readable, _, _ = select.select([self.process.stdout], [], [], remaining)
            require(bool(readable), "MCP reply timed out")
            block = os.read(self.process.stdout.fileno(), 65536)
            require(bool(block), "MCP adapter exited without a response")
            self.pending_output.extend(block)
        data = bytes(self.pending_output[:end])
        del self.pending_output[:end + 1]
        return parse(data)

    def send(self, method: str, params: Json, *, notify: bool = False) -> Json:
        self.write(self.request(method, params, notify=notify))
        if notify:
            return {}
        reply = self.receive()
        require(reply.get("id") == self.identifier and "error" not in reply, f"MCP reply: {reply}")
        return object_from(reply["result"])

    @staticmethod
    def text(result: Json) -> str:
        require(not result.get("isError"), f"MCP tool failed: {result}")
        return str(object_from(cast(list[object], result["content"])[0])["text"])

    def content(self, name: str, args: Json) -> str:
        return self.text(self.send("tools/call", {"name": name, "arguments": args}))

    def tool(self, name: str, args: Json) -> Json:
        return parse(self.content(name, args))

    def search(self, query: str, *, mode: str = "exact", top_k: int = 10) -> Json:
        return self.tool("mvec_search", {"query": query, "top_k": top_k, "mode": mode})

    def compact_search(self, query: str, top_k: int) -> Json:
        return locations(self.content("mvec_search", {"query": query, "top_k": top_k}))

    def pipeline(self, queries: Sequence[str], *, mode: str = "exact") -> list[tuple[float, Json]]:
        first_id = self.identifier + 1
        start = time.perf_counter_ns()
        packet = b"".join(self.request("tools/call", {
            "name": "mvec_search", "arguments": {"query": query, "top_k": 10, "mode": mode}
        }) for query in queries)
        assert self.process.stdin is not None
        # A burst is sent before replies are read even against the serial
        # baseline, so it must fit in one atomic pipe write.
        require(len(packet) <= os.fpathconf(self.process.stdin.fileno(), "PC_PIPE_BUF"),
                "Reduce --concurrency to fit the pipelined requests in one pipe burst")
        self.write(packet)
        received: dict[int, tuple[float, Json]] = {}
        for _ in queries:
            reply = self.receive()
            elapsed = (time.perf_counter_ns() - start) / 1e6
            identifier = cast(int, reply.get("id"))
            require(isinstance(identifier, int) and first_id <= identifier <= self.identifier
                    and identifier not in received and "error" not in reply, f"Pipelined MCP reply: {reply}")
            received[identifier] = (elapsed, parse(self.text(object_from(reply["result"]))))
        return [received[identifier] for identifier in range(first_id, self.identifier + 1)]

    def close(self) -> None:
        if self.process.stdin is not None:
            try:
                self.process.stdin.close()
            except BrokenPipeError:
                pass
        try:
            self.process.wait(timeout=10)
        except subprocess.TimeoutExpired:
            self.process.kill()
            self.process.wait()
        if self.process.stdout is not None:
            self.process.stdout.close()


def mcp_client(stack: ExitStack, instance: Project, *, compact: bool = False) -> Mcp:
    mcp = Mcp(instance, compact=compact)
    stack.callback(mcp.close)
    return mcp


def locations(response: str) -> Json:
    entries = [line.split()[0] for line in response.splitlines() if line.strip()]
    require(len(entries) > 0 and all(":" in line for line in entries), "Expected compact file:line results")
    return {"locations": entries}


def counter_delta(before: Counter[str], after: Counter[str]) -> dict[str, int]:
    return {name: after[name] - before[name] for name in sorted(before.keys() | after.keys())}


def time_one(operation: Task) -> tuple[float, Json]:
    start = time.perf_counter_ns()
    result = operation()
    return (time.perf_counter_ns() - start) / 1e6, result


def digest_results(results: Sequence[Json]) -> str | None:
    if not results:
        return None
    # Raw scores can differ in last-place bits across kernels; path+offset+text validates
    # the complete ranked answer without requiring identical floating-point accumulation.
    signatures: list[object]
    if all("hits" in item for item in results):
        signatures = [
            [(h["path"], h["start_offset"], h["end_offset"], h["chunk"]) for h in hits(result)]
            for result in results
        ]
    elif all("locations" in item for item in results):
        signatures = [item["locations"] for item in results]
    else:
        return None
    return hashlib.sha256(json.dumps(signatures, ensure_ascii=False).encode()).hexdigest()


def measure(server: LoopbackProvider, tasks: Sequence[Task], parallelism: int = 1) -> Sample:
    before = server.snapshot()
    start = time.perf_counter_ns()
    if parallelism > 1:
        with ThreadPoolExecutor(parallelism) as pool:
            result = list(pool.map(time_one, tasks))
    else:
        result = [time_one(task) for task in tasks]
    elapsed = (time.perf_counter_ns() - start) / 1e6
    return Sample([duration for duration, _ in result], elapsed,
                  counter_delta(before, server.snapshot()), digest_results([item for _, item in result]))


def independent(server: LoopbackProvider, task: Callable[[int], Sample], count: int) -> Sample:
    before = server.snapshot()
    samples = [task(i) for i in range(count)]
    digests = [sample.result_digest for sample in samples]
    return Sample(
        [elapsed for sample in samples for elapsed in sample.durations_ms],
        sum(sample.elapsed_ms for sample in samples),
        counter_delta(before, server.snapshot()),
        hashlib.sha256(json.dumps(digests).encode()).hexdigest() if all(digests) else None,
    )


def measure_pipeline(mcp: Mcp, options: Options, server: LoopbackProvider) -> Sample:
    before = server.snapshot()
    start = time.perf_counter_ns()
    results: list[tuple[float, Json]] = []
    for batch_start in range(0, options.samples, options.concurrency):
        indices = range(batch_start, min(batch_start + options.concurrency, options.samples))
        results.extend(mcp.pipeline([generated_query(index, "shared MCP pipe") for index in indices]))
    elapsed = (time.perf_counter_ns() - start) / 1e6
    return Sample([duration for duration, _ in results], elapsed,
                  counter_delta(before, server.snapshot()), digest_results([item for _, item in results]))


def generated_query(index: int, phase: str) -> str:
    return f"{phase}: how does compiler pipeline {index:05} lower literal operands before block sealing?"


def require_revision(result: Json, index: int, query: str) -> Json:
    top = hits(result)
    require(bool(top) and top[0]["path"] == fixture_path(index) and top[0]["chunk"] == query,
            f"Exact lookup must return the latest revision: {fixture_path(index)}")
    return result


def search_revision(instance: Project, index: int, query: str) -> Json:
    return require_revision(instance.search(query), index, query)


def warm_metrics(instance: Project, options: Options, server: LoopbackProvider,
                 cases: dict[str, Sample]) -> None:
    with ExitStack() as stack:
        mcp = mcp_client(stack, instance)
        mcp.search("warm transport and first query", top_k=10)
        if "warm_cli" in options.cases:
            cases["warm_cli"] = measure(server, [
                partial(instance.search, generated_query(i, "CLI")) for i in range(options.samples)
            ])
        if "warm_mcp_distinct" in options.cases:
            cases["warm_mcp_distinct"] = measure(server, [
                partial(mcp.search, generated_query(i, "MCP")) for i in range(options.samples)
            ])
        if "warm_mcp_repeat" in options.cases:
            query = "Where does the compiler lower literal operands?"
            mcp.search(query)
            cases["warm_mcp_repeat"] = measure(server, [lambda: mcp.search(query)] * options.samples)
        if "pipeline_mcp_distinct" in options.cases:
            cases["pipeline_mcp_distinct"] = measure_pipeline(mcp, options, server)
        if options.cases.intersection(("warm_mcp_parallel", "cold_query_mcp_parallel")):
            peers = [mcp_client(stack, instance) for _ in range(options.concurrency)]
            for name in ("warm_mcp_parallel", "cold_query_mcp_parallel"):
                if name not in options.cases:
                    continue
                jobs: list[Task] = []
                for i in range(0, options.samples, options.concurrency):
                    barrier = Barrier(options.concurrency)
                    for j, peer in enumerate(peers):
                        query = generated_query(i + j if name == "warm_mcp_parallel" else i, name)
                        def job(peer: Mcp = peer, query: str = query, barrier: Barrier = barrier) -> Json:
                            barrier.wait(timeout=15)
                            return peer.search(query)
                        jobs.append(job)
                cases[name] = measure(server, jobs, parallelism=options.concurrency)
        if "summary_cache_only" in options.cases:
            cases["summary_cache_only"] = measure(server, [
                lambda: mcp.tool("mvec_summary", {"path": fixture_path(0), "cache_only": True})
            ] * options.samples)


def changes(instance: Project, options: Options, server: LoopbackProvider, many: bool) -> Sample:
    def one(case: int) -> Sample:
        index = 0
        first = 10000 if many else 10
        steps = options.edit_burst if many else 1
        query = ""
        for stage in range(steps):
            query = instance.rewrite(index, first + case * steps + stage)
        instance.wait_pending()
        return measure(server, [lambda: require_revision(instance.search(query), index, query)])
    return independent(server, one, options.samples if not many else options.cold_samples)


def shutdown_metrics(instance: Project) -> dict[str, int]:
    live = instance.footprint()
    instance.stop()
    after = instance.footprint()
    return live | {"checkpointed_index_db_bytes": after["index_db_bytes"]}


def measure_retired_churn(instance: Project, options: Options,
                          server: LoopbackProvider) -> tuple[Sample, dict[str, int]]:
    sentinel = fixture_text(0)
    draft_path = instance.root / "draft.cs"

    def write_draft(revision: int) -> str:
        # A long working draft modelled on a single generated C# source file. Each
        # chunk changes, with a stable live file and vector count across revisions.
        tag = f"// Working draft revision {revision:05};"
        draft_path.write_text("\n".join(
            tag + fixture_text(index + 100_000, revision)
            for index in range(options.churn_sections)
        ), encoding="utf-8")
        return tag

    write_draft(0)
    require_revision(instance.search(sentinel, top_k=2), 0, sentinel)
    initial = shutdown_metrics(instance)
    require_revision(instance.search(sentinel, top_k=2), 0, sentinel)
    stable = instance.run("status")

    def one(case: int) -> Sample:
        tag = write_draft(case + 1)
        instance.wait_pending()
        def verify() -> Json:
            result = require_revision(instance.search(sentinel, top_k=2), 0, sentinel)
            require(any(hit["path"] == "draft.cs" and tag in str(hit["chunk"]) for hit in hits(result)),
                    "Draft lookup must return the newest revision")
            return result
        return measure(server, [verify])

    sample = independent(server, one, options.churn_rounds)
    status = instance.run("status")
    require(status["files"] == stable["files"] == 2 and status["vectors"] == stable["vectors"],
            "Churn must keep both file count and live vector count stable")
    footprint = shutdown_metrics(instance)
    footprint["live_vectors"] = cast(int, status["vectors"])
    footprint["initial_checkpointed_index_db_bytes"] = initial["checkpointed_index_db_bytes"]
    footprint["churn_checkpointed_growth_bytes"] = (
        footprint["checkpointed_index_db_bytes"] - initial["checkpointed_index_db_bytes"]
    )
    return sample, footprint


def measure_summary_hit(instance: Project, options: Options, server: LoopbackProvider) -> Sample:
    source = "\n".join(fixture_text(index) for index in range(90))
    summary = "Lowers compiler graphs into materialized operands before sealing blocks. " * 14
    filename = "backend.cs"
    payload = source.encode()
    (instance.root / filename).write_bytes(payload)
    instance.run("status")
    instance.stop()
    profile = hashlib.sha256(b"chatgpt-responses/v1\nfixture").hexdigest()
    version = hashlib.sha256(payload).hexdigest()
    with sqlite3.connect(instance.state / "index.db") as db:
        db.execute("INSERT INTO summaries VALUES (?, ?, ?, ?)", (profile, version, source, summary))
        db.execute("INSERT INTO summary_paths VALUES (?, ?, ?)", (profile, filename, version))
    db.close()
    with ExitStack() as stack:
        mcp = mcp_client(stack, instance)

        def exact_hit() -> Json:
            response = mcp.tool("mvec_summary", {"path": filename, "cache_only": True})
            require(response["cache"] == "exact" and response["summary_hash"] == version
                    and response["summary"] == summary, "Expected the seeded summary version")
            return response

        exact_hit()
        return measure(server, [exact_hit] * options.samples)


def measure_agent_session(variant: Variant, base: Path, server: LoopbackProvider,
                          options: Options, real: dict[str, bytes]) -> Sample:
    def one(case: int) -> Sample:
        with project(variant, base / f"a{case}", server, options, options.cold_files, real) as instance:
            def session() -> Json:
                complete: list[Json] = []
                with ExitStack() as stack:
                    mcp = mcp_client(stack, instance)

                    def search(query: str) -> Json:
                        result = mcp.search(query)
                        complete.extend(hits(result))
                        return result

                    location = fixture_text(0)
                    require_revision(search(location), 0, location)
                    questions = [generated_query(index, "agent initial exploration") for index in range(8)]
                    for _, response in mcp.pipeline(questions):
                        complete.extend(hits(response))
                    for query in (*questions, *questions):
                        search(query)
                    for stage in range(options.edit_burst):
                        location = instance.rewrite(0, stage + 1)
                    deadline = time.monotonic() + 10
                    while mcp.tool("mvec_status", {})["pending_paths"] == 0:
                        require(time.monotonic() < deadline, "MCP watcher status did not observe the draft")
                        time.sleep(0.005)
                    require_revision(search(location), 0, location)
                    for query in (*questions[:6], *[generated_query(index, "agent follow-up") for index in range(4)]):
                        search(query)
                return {"hits": complete}
            return measure(server, [session])

    return independent(server, one, options.cold_samples)


def measure_variant(variant: Variant, base: Path, server: LoopbackProvider, options: Options,
                    real: dict[str, bytes], ann_snapshot: Path) -> Json:
    samples: dict[str, Sample] = {}
    footprints: dict[str, object] = {}
    search_comparison: Json = {}
    paths = [fixture_path(i) for i in range(min(8, options.cold_files))]
    ann_cases = {"large_exact", "large_ann"}
    flat_cases = {"large_flat_exact", "compact_cli_top100", "compact_mcp_top100"}
    warm_cases = set(DEFAULT_CASES) - {
        "cli_startup", "cold_cli", "reopen_cli", "reopen_after_edits_cli", "summary_cache_hit"
    } - ann_cases - flat_cases
    if "cli_startup" in options.cases:
        def startup() -> Json:
            process = subprocess.run([variant.binary, "--help"], cwd=ROOT, capture_output=True,
                                     timeout=TIMEOUT, check=False)
            require(process.returncode == 0 and b"Usage:" in process.stdout, "CLI help failed")
            return {}
        samples["cli_startup"] = measure(server, [startup] * options.samples)
    if options.cases.intersection(("cold_cli", "reopen_cli", "reopen_after_edits_cli")):
        cold_samples: dict[str, list[Sample]] = {}
        for trial in range(options.cold_samples):
            with project(variant, base / f"c{trial}", server, options, options.cold_files, real) as instance:
                query = fixture_text(0)
                required = partial(search_revision, instance, 0, query)
                cold_samples.setdefault("cold_cli", []).append(measure(server, [required]))
                if "reopen_cli" in options.cases:
                    instance.stop()
                    cold_samples.setdefault("reopen_cli", []).append(measure(server, [required]))
                if "reopen_after_edits_cli" in options.cases:
                    instance.stop()
                    query = instance.rewrite(0, trial + 100)
                    for index in range(1, len(paths)):
                        instance.rewrite(index, trial + 100)
                    cold_samples.setdefault("reopen_after_edits_cli", []).append(
                        measure(server, [partial(search_revision, instance, 0, query)])
                    )
        for name, raw in cold_samples.items():
            if name in options.cases:
                counters: Counter[str] = Counter()
                for sample in raw:
                    counters.update(sample.counters)
                samples[name] = Sample(
                    [value for sample in raw for value in sample.durations_ms],
                    sum(sample.elapsed_ms for sample in raw),
                    dict(counters),
                    hashlib.sha256(json.dumps([sample.result_digest for sample in raw]).encode()).hexdigest(),
                )
    if options.cases.intersection(warm_cases):
        with project(variant, base / "w", server, options, options.cold_files, real) as instance:
            warm_metrics(instance, options, server, samples)
            for name, many in (("edit_then_search", False), ("burst_edits_then_search", True)):
                if name in options.cases:
                    samples[name] = changes(instance, options, server, many)
            footprints["warm"] = shutdown_metrics(instance)
    if options.cases.intersection(ann_cases):
        with project(variant, base / "l", server, options, options.files, real, ann=True) as instance:
            init = measure(server, [lambda: instance.search(fixture_text(0), mode="exact")])
            samples["large_index_and_train"] = init
            database = instance.state / "index.db"
            replay = ann_snapshot.exists()
            footprints["large"] = shutdown_metrics(instance)
            if replay:
                # The candidate's own new build is measured above; its warm queries
                # instead replay the reference's trained model on identical inputs.
                shutil.copyfile(ann_snapshot, database)
            else:
                shutil.copyfile(database, ann_snapshot)
            with ExitStack() as stack:
                mcp = mcp_client(stack, instance)
                indices = [(i * 919) % options.files for i in range(options.samples)]
                for mode in ("exact", "ann"):
                    name = f"large_{mode}"
                    if name in options.cases:
                        tag = f"fixture {mode}\n"
                        require(mcp.search(tag + fixture_text(0, -1), mode=mode)["mode"] == mode, f"{mode} mode not ready")
                        samples[name] = measure(server, [
                            partial(mcp.search, tag + fixture_text(index), mode=mode)
                            for index in indices
                        ])
                if options.cases.issuperset(("large_exact", "large_ann")):
                    overlap = []
                    for index in indices[:min(20, len(indices))]:
                        query = fixture_text(index)
                        correct = {str(hit["path"]) for hit in hits(mcp.search(query, mode="exact"))}
                        found = {str(hit["path"]) for hit in hits(mcp.search(query, mode="ann"))}
                        overlap.append(len(correct & found) / len(correct))
                    search_comparison = {
                        "ann_recall_at_10": statistics.mean(overlap), "queries": len(overlap),
                        "index_snapshot": "baseline" if replay else "baseline_origin",
                    }
            footprints["large_shared"] = shutdown_metrics(instance)
    if options.cases.intersection(flat_cases):
        with project(variant, base / "f", server, options, options.files, real) as instance:
            samples["large_flat_index"] = measure(server, [lambda: instance.search(fixture_text(0), top_k=10)])
            indices = [(i * 919) % options.files for i in range(options.samples)]
            with ExitStack() as stack:
                if "large_flat_exact" in options.cases:
                    mcp = mcp_client(stack, instance)
                    mcp.search("warm flat mode")
                    samples["large_flat_exact"] = measure(server, [
                        partial(mcp.search, "fixture flat\n" + fixture_text(index))
                        for index in indices
                    ])
                if "compact_cli_top100" in options.cases:
                    samples["compact_cli_top100"] = measure(server, [
                        partial(instance.compact_search, generated_query(i, "large CLI compact"), 100)
                        for i in range(options.samples)
                    ])
                if "compact_mcp_top100" in options.cases:
                    compact = mcp_client(stack, instance, compact=True)
                    compact.content("mvec_search", {"query": "warm MCP compact", "top_k": 10})
                    samples["compact_mcp_top100"] = measure(server, [
                        partial(compact.compact_search, generated_query(i, "large MCP compact"), 100)
                        for i in range(options.samples)
                    ])
            footprints["large_flat"] = shutdown_metrics(instance)
    if "retired_cache_churn" in options.cases:
        with project(variant, base / "r", server, options, 1, {}) as instance:
            samples["retired_cache_churn"], footprints["retired_cache_churn"] = measure_retired_churn(
                instance, options, server
            )
    if "summary_cache_hit" in options.cases:
        with project(variant, base / "s", server, options, 0, {}) as instance:
            samples["summary_cache_hit"] = measure_summary_hit(instance, options, server)
    if "agent_session" in options.cases:
        samples["agent_session"] = measure_agent_session(variant, base, server, options, real)
    return {
        "binary": str(variant.binary), "config_overrides": variant.settings,
        "workloads": {k: summarize(v) for k, v in samples.items()},
        "footprint": footprints, "search_quality": search_comparison,
    }


def percentile(values: Sequence[float], rank: float) -> float:
    return sorted(values)[math.ceil(rank * len(values)) - 1]


def summarize(sample: Sample) -> Json:
    return asdict(sample) | {
        "samples": len(sample.durations_ms), "median_ms": statistics.median(sample.durations_ms),
        "p95_ms": percentile(sample.durations_ms, 0.95),
        "operations_per_second": len(sample.durations_ms) / (sample.elapsed_ms / 1000),
    }


def compare(variants: dict[str, Json], baseline: str) -> Json:
    comparison: Json = {}
    base = object_from(variants[baseline]["workloads"])
    for label, variant in variants.items():
        if label == baseline:
            continue
        tests: Json = {}
        for name, result in object_from(variant["workloads"]).items():
            first, second = object_from(base[name]), object_from(result)
            digest = first["result_digest"]
            tests[name] = {
                "median_speedup": float(cast(float, first["median_ms"])) / float(cast(float, second["median_ms"])),
                "p95_speedup": float(cast(float, first["p95_ms"])) / float(cast(float, second["p95_ms"])),
                "throughput_ratio": float(cast(float, second["operations_per_second"]))
                    / float(cast(float, first["operations_per_second"])),
                "same_ranked_result": digest == second["result_digest"] if digest is not None else None,
            }
        comparison[label] = tests
    return comparison


def compare_footprints(variants: dict[str, Json], baseline: str) -> Json:
    comparison: Json = {}
    base = object_from(variants[baseline]["footprint"])
    for label, variant in variants.items():
        if label == baseline:
            continue
        comparison[label] = {
            corpus: {
                name: float(cast(int, object_from(base[corpus])[name])) / float(cast(int, value))
                for name, value in object_from(details).items()
                if name.endswith("_bytes") and value and name in object_from(base[corpus])
            }
            for corpus, details in object_from(variant["footprint"]).items()
        }
    return comparison


def parse_arguments() -> tuple[list[Variant], Options, Path]:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--binary", required=True, action="append", metavar="LABEL=PATH",
                        help="First binary is the baseline; repeat for additional candidates.")
    parser.add_argument("--samples", type=int, default=32)
    parser.add_argument("--cold-samples", type=int, default=5)
    parser.add_argument("--files", type=int, default=1200, help="Generated files in the exact/ANN corpus.")
    parser.add_argument("--cold-files", type=int, default=48, help="Generated files in the CLI/MCP corpus.")
    parser.add_argument("--dimensions", type=int, default=1024)
    parser.add_argument("--concurrency", type=int, default=8)
    parser.add_argument("--rtt-ms", type=float, default=0.0, help="Fixed extra delay per provider response.")
    parser.add_argument("--edit-burst", type=int, default=12)
    parser.add_argument("--churn-rounds", type=int, default=48)
    parser.add_argument("--churn-sections", type=int, default=48, help="Sections in the long draft churn fixture.")
    parser.add_argument("--set", action="append", default=[], metavar="LABEL:SECTION.KEY=TOML_SCALAR",
                        help="Override a variant's query cache, retired cache, parallelism, or ANN tuning.")
    parser.add_argument("--case", action="append", choices=CASES, help="Repeat to select focused workloads.")
    parser.add_argument("--telemetry", type=Path, help="Separate capture run; product instrumentation is disabled otherwise.")
    parser.add_argument("--output", required=True, type=Path, help="Write raw samples and comparisons as JSON.")
    args = parser.parse_args()
    variants = []
    for value in cast(list[str], args.binary):
        label, delim, binary = value.partition("=")
        if not delim or not label or not binary or not all(c.isalnum() or c in "_-" for c in label):
            parser.error("--binary must be LABEL=PATH; use letters, numbers, hyphens, or underscores in labels")
        variants.append(Variant(label, Path(binary).resolve(strict=True)))
    if len(variants) != len({v.label for v in variants}):
        parser.error("binary labels must be distinct")
    labels = {variant.label: variant for variant in variants}
    for assignment in cast(list[str], args.set):
        label, _, rest = assignment.partition(":")
        key, _, value = rest.partition("=")
        try:
            parsed = tomllib.loads(f"value={value}")
        except tomllib.TOMLDecodeError:
            parser.error(f"Invalid TOML value in {assignment}")
        if label not in labels or key not in TUNABLES or set(parsed) != {"value"} or not isinstance(
            parsed.get("value"), (bool, int, float)
        ) or "\n" in value:
            parser.error(f"Unknown variant or expected an allowed performance knob in {assignment}")
        labels[label].settings[key] = value
    if min(args.samples, args.cold_samples, args.concurrency, args.edit_burst, args.cold_files,
           args.churn_rounds, args.churn_sections) < 1:
        parser.error("sample counts, edit counts, concurrency, and cold files must be positive")
    if args.files < 32 or not 1 <= args.dimensions <= 16384 or args.rtt_ms < 0:
        parser.error("use at least 32 large-corpus files, dimensions in 1..16384, and non-negative added RTT")
    return variants, Options(
        args.samples, args.cold_samples, args.files, args.cold_files, args.dimensions, args.concurrency,
        args.rtt_ms, args.edit_burst, args.churn_rounds, args.churn_sections, frozenset(args.case or DEFAULT_CASES),
        args.telemetry.resolve() if args.telemetry else None,
    ), args.output


def host() -> Json:
    cpu = Path("/proc/cpuinfo").read_text()
    model = next((line.split(":", 1)[1].strip() for line in cpu.splitlines() if line.startswith("model name")),
                 platform.processor())
    return {"os": platform.platform(), "arch": platform.machine(), "cpu": model,
            "affinity_cpus": len(os.sched_getaffinity(0)), "python": platform.python_version()}


def main() -> None:
    if not sys.platform.startswith("linux"):
        raise SystemExit("The benchmark runner uses Linux /proc and SO_PEERCRED for resource accounting and teardown.")
    variants, options, output = parse_arguments()
    scratch = ROOT / ".temp"
    scratch.mkdir(exist_ok=True)
    results: dict[str, Json] = {}
    real = tracked_snapshot()
    with TemporaryDirectory(prefix="b", dir=scratch) as root, provider(options.rtt_ms) as fixture:
        for index, variant in enumerate(variants):
            print(f"Benchmarking {variant.label}: {variant.binary}", file=sys.stderr, flush=True)
            location = Path(root) / str(index)
            location.mkdir()
            results[variant.label] = measure_variant(
                variant, location, fixture, options, real, Path(root) / "ann-reference.sqlite"
            )
    options_json = asdict(options) | {"cases": sorted(options.cases), "telemetry": str(options.telemetry)
                                     if options.telemetry else None}
    report = {
        "schema_version": 1, "host": host(), "settings": options_json,
        "corpus_git_sha": subprocess.check_output(["git", "-C", str(ROOT), "rev-parse", "HEAD"]).decode().strip(),
        "baseline": variants[0].label, "variants": results, "comparisons": compare(results, variants[0].label),
        "footprint_ratios": compare_footprints(results, variants[0].label),
    }
    output.parent.mkdir(exist_ok=True, parents=True)
    output.write_text(json.dumps(report, indent=2) + "\n", encoding="utf-8")
    for label, result in results.items():
        print(f"\n{label:>12}   {'workload':30}  {'n':>4}  {'p50 ms':>10}  {'p95 ms':>10}  {'doc/queries':>13}")
        for name, value in object_from(result["workloads"]).items():
            item = object_from(value)
            counters = object_from(item["counters"])
            print(f"{'':>12}   {name:30}  {item['samples']:>4}  {item['median_ms']:>10.2f}"
                  f"  {item['p95_ms']:>10.2f}  {counters.get('document_inputs', 0):>5}/"
                  f"{counters.get('query_inputs', 0):<7}")
    print(f"\nArtifact: {output}")


if __name__ == "__main__":
    main()
