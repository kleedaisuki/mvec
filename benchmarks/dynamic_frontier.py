#!/usr/bin/env python3
"""Measure a verified mvec HNSW graph's native effort/recall frontier."""

from __future__ import annotations

import argparse
import ctypes
import hashlib
import json
import statistics
import time
from pathlib import Path
from typing import cast

from dynamic_search import distribution, load_corpus, percentile


def arguments() -> argparse.Namespace:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--dataset", type=Path, required=True)
    parser.add_argument("--graph", type=Path, required=True)
    parser.add_argument("--extension", type=Path, required=True, help="Published mvec_hnsw shared library")
    parser.add_argument("--effort", type=int, action="append", required=True)
    parser.add_argument("--queries", type=int, default=192)
    parser.add_argument("--skip", type=int, default=65, help="Hold out the leading warm-up queries")
    parser.add_argument("--seed", type=int, default=42)
    parser.add_argument("--top-k", type=int, default=10)
    parser.add_argument("--candidates", type=int, default=40)
    parser.add_argument("--size", type=int, default=0, help="Train row prefix used by the graph (0 = all)")
    parser.add_argument("--chunks-per-file", type=int, default=1, help="Adjacent training rows per distinct file")
    parser.add_argument("--output", type=Path)
    args = parser.parse_args()
    if min(args.queries, args.top_k, args.candidates, *args.effort) < 1:
        parser.error("Query count, top-k, candidates and effort must be positive")
    if args.top_k > args.candidates or min(args.skip, args.size) < 0:
        parser.error("Candidate count must cover top-k and sizes must be nonnegative")
    if not 1 <= args.chunks_per_file <= 64:
        parser.error("--chunks-per-file must be between 1 and 64")
    stamp = args.graph.with_name(args.graph.name + ".stamp")
    if not stamp.is_file():
        parser.error("Expected a complete graph and stamp produced by mvec")
    lines = stamp.read_text().splitlines()
    with args.graph.open("rb") as file:
        actual = hashlib.file_digest(file, "sha256").hexdigest()
    if len(lines) != 3 or lines[2].lower() != actual:
        parser.error("The graph payload does not match the saved checkpoint stamp")
    return args


def load_graph(path: Path, extension: Path, dimensions: int, vectors: int) -> tuple[ctypes.CDLL, int]:
    lib = ctypes.CDLL(str(extension.resolve(strict=True)))
    lib.mvec_hnsw_load.argtypes = [ctypes.c_int, ctypes.c_int, ctypes.c_int, ctypes.c_char_p]
    lib.mvec_hnsw_load.restype = ctypes.c_void_p
    lib.mvec_hnsw_free.argtypes = [ctypes.c_void_p]
    lib.mvec_hnsw_free.restype = None
    lib.mvec_hnsw_search.argtypes = [
        ctypes.c_void_p,
        ctypes.POINTER(ctypes.c_float),
        ctypes.c_int,
        ctypes.c_int,
        ctypes.POINTER(ctypes.c_int64),
        ctypes.POINTER(ctypes.c_float),
    ]
    lib.mvec_hnsw_search.restype = ctypes.c_int
    graph = cast(int | None, lib.mvec_hnsw_load(dimensions, vectors, 10_000_000, bytes(path.resolve(strict=True))))
    if graph is None:
        raise ValueError("The supplied graph does not match the dataset size or dimensions")
    return lib, graph


def main() -> None:
    args = arguments()
    corpus = load_corpus(args.dataset, args.size, args.queries + args.skip, args.top_k, args.seed, args.chunks_per_file)
    lib, graph = load_graph(args.graph, args.extension, corpus.dimensions, corpus.size)
    efforts = sorted(set(args.effort))
    latencies: dict[int, list[float]] = {effort: [] for effort in efforts}
    recalls: dict[int, list[float]] = {effort: [] for effort in efforts}
    underfilled = dict.fromkeys(efforts, 0)
    ids = (ctypes.c_int64 * args.candidates)()
    distances = (ctypes.c_float * args.candidates)()
    try:
        # Rotate the order for each query so the first operating point is not
        # systematically measured with the coldest CPU/cache state.
        for index in range(args.skip, args.queries + args.skip):
            vector = corpus.queries[index].ctypes.data_as(ctypes.POINTER(ctypes.c_float))
            offset = index % len(efforts)
            for effort in efforts[offset:] + efforts[:offset]:
                started = time.perf_counter_ns()
                count = lib.mvec_hnsw_search(graph, vector, args.candidates, effort, ids, distances)
                latencies[effort].append((time.perf_counter_ns() - started) / 1e6)
                if count < args.top_k:
                    raise RuntimeError(f"Native HNSW returned {count} of {args.top_k} expected IDs")
                projected = dict.fromkeys((label - 1) // corpus.chunks_per_file for label in ids[:count])
                observed = set(list(projected)[: args.top_k])
                underfilled[effort] += len(observed) < args.top_k
                recalls[effort].append(len(observed & corpus.labels[index]) / args.top_k)
    finally:
        lib.mvec_hnsw_free(graph)
    result = {
        str(ef): {
            "native_latency_ms": distribution(latencies[ef]),
            "mean_public_recall": statistics.mean(recalls[ef]),
            "p05_public_recall": percentile(recalls[ef], 0.05),
            "underfilled": underfilled[ef],
        }
        for ef in efforts
    }
    text = json.dumps(result, indent=2) + "\n"
    if args.output is not None:
        args.output.write_text(text, encoding="utf-8")
    print(text, end="")


if __name__ == "__main__":
    main()
