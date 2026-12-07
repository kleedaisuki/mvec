#!/usr/bin/env python3
"""Measure the first query and the reopen on a one-chunk-per-file project."""

from __future__ import annotations

import argparse
import json
import subprocess
import time
from collections import Counter
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path
from statistics import median
from tempfile import TemporaryDirectory
from threading import Lock, Thread
from typing import Any

COUNTS: Counter[str] = Counter()
LOCK = Lock()
RTT = 0.0


class Provider(BaseHTTPRequestHandler):
    protocol_version = "HTTP/1.1"

    def log_message(self, format: str, *args: object) -> None:
        pass

    def do_POST(self) -> None:
        length = self.headers.get("Content-Length")
        if length is not None:
            content = self.rfile.read(int(length))
        else:
            chunks: list[bytes] = []
            while size := int(self.rfile.readline().strip(), 16):
                chunks.append(self.rfile.read(size))
                self.rfile.read(2)
            self.rfile.readline()
            content = b"".join(chunks)
        body = json.loads(content)
        role = str(body["input_type"])
        with LOCK:
            COUNTS[role + "_inputs"] += len(body["input"])
            COUNTS[role + "_requests"] += 1
        time.sleep(RTT)
        response = json.dumps(
            {
                "data": [
                    {"index": i, "embedding": [1.0] + [0.0] * 31}
                    for i, _ in enumerate(body["input"])
                ]
            }
        ).encode()
        self.send_response(200)
        self.send_header("Content-Type", "application/json")
        self.send_header("Content-Length", str(len(response)))
        self.end_headers()
        self.wfile.write(response)


def cli(binary: Path, project: Path, *args: str) -> Any:
    completed = subprocess.run(
        [binary, *args],
        cwd=project,
        check=True,
        capture_output=True,
        text=True,
        timeout=180,
    )
    return json.loads(completed.stdout)["result"] if args[0] != "init" else None


def daemon_start(binary: Path, project: Path) -> subprocess.Popen[bytes]:
    daemon = subprocess.Popen(
        [binary, "serve"],
        cwd=project,
        stdout=subprocess.DEVNULL,
        stderr=subprocess.PIPE,
    )
    until = time.monotonic() + 5
    while not (project / ".mvec/mvec.sock").exists():
        if time.monotonic() > until or daemon.poll() is not None:
            daemon_stop(daemon)
            raise RuntimeError("foreground daemon did not start")
        time.sleep(0.005)
    return daemon


def daemon_stop(daemon: subprocess.Popen[bytes]) -> None:
    if daemon.poll() is None:
        daemon.terminate()
    _, stderr = daemon.communicate(timeout=20)
    if daemon.returncode:
        raise RuntimeError(stderr.decode())


def hwm_kib(daemon: subprocess.Popen[bytes]) -> int:
    lines = Path(f"/proc/{daemon.pid}/status").read_text().splitlines()
    return int(next(line.split()[1] for line in lines if line.startswith("VmHWM:")))


def execute(
    binary: Path,
    project: Path,
    endpoint: str,
    size: int,
    n: int,
    batch_size: int,
    parallelism: int,
) -> dict[str, int | float]:
    cli(binary, project, "init")
    (project / ".mvec/config.toml").write_text(f'''
[embedding]
provider = "openrouter"
model = "mongodb/voyage-code-4"
dimensions = 32
batch_size = {batch_size}
document_parallelism = {parallelism}
endpoint = "{endpoint}"
key_env = "MVEC_BENCH_EMBEDDING_KEY_UNUSED"
[index]
chunk_chars = 16000
max_file_bytes = 16384
''')
    for i in range(n):
        directory = project / f"set-{i // 100:03d}"
        directory.mkdir(exist_ok=True)
        (directory / f"feature_{i:05d}.cs").write_text(
            (
                f"// generated controller {i:05d}\n"
                + "\n".join(
                    f"public static int Step{j}(int value) => (value + {i}) * {j + 1};"
                    for j in range(500)
                )
            )[:size],
        )
    daemon = daemon_start(binary, project)
    try:
        COUNTS.clear()
        mark = time.perf_counter()
        response = cli(
            binary, project, "search", "generated controller", "--top-k", "10"
        )
        cold = (time.perf_counter() - mark) * 1000
        assert len(response["hits"]) == 10
        status = cli(binary, project, "status")
        assert status["files"] == n
        first = hwm_kib(daemon)
        with LOCK:
            requests = COUNTS["search_document_requests"]
            inputs = COUNTS["search_document_inputs"]
    finally:
        daemon_stop(daemon)
    daemon = daemon_start(binary, project)
    try:
        COUNTS.clear()
        mark = time.perf_counter()
        assert len(cli(binary, project, "search", "generated controller")["hits"]) == 10
        reopen = (time.perf_counter() - mark) * 1000
        assert cli(binary, project, "status")["files"] == n
        second = hwm_kib(daemon)
        with LOCK:
            assert COUNTS["search_document_requests"] == 0
    finally:
        daemon_stop(daemon)
    return {
        "cold_ms": cold,
        "reopen_ms": reopen,
        "requests": requests,
        "inputs": inputs,
        "cold_hwm_kib": first,
        "reopen_hwm_kib": second,
    }


def main() -> None:
    global RTT
    parser = argparse.ArgumentParser()
    parser.add_argument("binary", type=Path)
    parser.add_argument("--repeats", type=int, default=3)
    parser.add_argument("--files", type=int, default=1200)
    parser.add_argument("--size", type=int, default=950)
    parser.add_argument("--batch-size", type=int, default=32)
    parser.add_argument("--parallelism", type=int, default=4)
    parser.add_argument("--rtt-ms", type=float, default=40)
    args = parser.parse_args()
    RTT = args.rtt_ms / 1000
    binary = args.binary.resolve()
    rows: list[dict[str, int | float]] = []
    temp = Path(__file__).resolve().parents[1] / ".temp"
    temp.mkdir(exist_ok=True)
    with ThreadingHTTPServer(("127.0.0.1", 0), Provider) as server:
        Thread(target=server.serve_forever, daemon=True).start()
        endpoint = f"http://127.0.0.1:{server.server_port}/embeddings"
        for _ in range(args.repeats):
            with TemporaryDirectory(prefix="ip.", dir=temp) as scratch:
                rows.append(
                    execute(
                        binary,
                        Path(scratch),
                        endpoint,
                        args.size,
                        args.files,
                        args.batch_size,
                        args.parallelism,
                    )
                )
        print(
            json.dumps(
                {
                    "binary": str(binary),
                    "files": args.files,
                    "size": args.size,
                    "rtt_ms": args.rtt_ms,
                    "batch_size": args.batch_size,
                    "document_parallelism": args.parallelism,
                    "samples": rows,
                    "median": {
                        key: median(row[key] for row in rows) for key in rows[0]
                    },
                },
                indent=2,
            )
        )
        server.shutdown()


if __name__ == "__main__":
    main()
