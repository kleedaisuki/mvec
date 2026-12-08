#!/usr/bin/env python3
"""Probe IVF file-level recall on a read-only copy of an existing mvec index."""

import argparse
import json
import math
import random
import sqlite3
import statistics
import time
from contextlib import closing
from pathlib import Path
from typing import TypeAlias

Probe: TypeAlias = tuple[int, int]
Hit: TypeAlias = tuple[str, float]
SQL = """
WITH nearest AS MATERIALIZED (SELECT rowid, distance AS d FROM vectors(?,?)),
ranked AS (
    SELECT c.path,n.d,row_number() OVER (PARTITION BY c.path ORDER BY n.d,c.start_offset) AS rank
    FROM nearest n CROSS JOIN chunks c ON c.embedding=n.rowid
    WHERE c.path<>?
)
SELECT path,d FROM ranked WHERE rank=1 ORDER BY d,path LIMIT 10
"""

def snapshot(path: Path, extension: Path, target: sqlite3.Connection) -> None:
    with closing(sqlite3.connect(path.resolve(strict=True).as_uri() + "?mode=ro", uri=True)) as source:
        source.backup(target)
    target.enable_load_extension(True)
    try:
        target.load_extension(str(extension.resolve(strict=True)))
    finally:
        target.enable_load_extension(False)

def rank(db: sqlite3.Connection, query: bytes, path: str, k: int, nprobe: int | None = None) -> list[Hit]:
    option = k if nprobe is None else json.dumps({"K": k, "nprobe": nprobe})
    return [(str(file), float(distance)) for file, distance in db.execute(SQL, (query, option, path))]

def replay(db: sqlite3.Connection, query_limit: int) -> dict[str, object]:
    mode = db.execute("SELECT value FROM metadata WHERE key='mode'").fetchone()
    if mode != ("exact",):
        raise ValueError("This benchmark requires a flat (exact) mvec checkpoint.")
    vectors = int(db.execute("SELECT count(*) FROM vectors").fetchone()[0])
    rows = db.execute("""
        SELECT c.path, e.vector FROM chunks c JOIN embeddings e ON c.embedding=e.id
        ORDER BY c.path,c.start_offset
    """)
    by_file: dict[str, list[bytes]] = {}
    for path, vector in rows:
        by_file.setdefault(str(path), []).append(bytes(vector))
    if len(by_file) < 11:
        raise ValueError("The reference needs at least 11 indexed files for a held-out top 10.")
    rng = random.Random(919)
    inputs = [(rng.choice(xs), path) for path, xs in by_file.items()]
    rng.shuffle(inputs)
    inputs = inputs[:query_limit]
    truth: list[set[str]] = []
    flat_timings: list[float] = []
    for query, path in inputs:
        start = time.perf_counter_ns()
        k = 10
        truth_hits = rank(db,query,path,k)
        while len(truth_hits) < 10 and k < vectors:
            k = min(vectors,k*2)
            truth_hits = rank(db,query,path,k)
        flat_timings.append((time.perf_counter_ns()-start)/1e6)
        truth.append({p for p,_ in truth_hits})
    buckets = min(128, max(2, math.isqrt(vectors)))
    options = json.dumps({"nbucket": buckets, "distance": "cos", "quantizer": "none"})
    build_start = time.perf_counter_ns()
    db.execute("""
        INSERT INTO vectors(cmd,arg)
        SELECT 'rebuild', vec1_train(e.vector,?)
        FROM (SELECT rowid AS id FROM vectors ORDER BY rowid) s CROSS JOIN embeddings e ON e.id=s.id
    """, (options,))
    db.commit()
    train_and_rebuild_ms = (time.perf_counter_ns() - build_start) / 1e6
    probes = sorted({max(1, int(fraction * buckets)) for fraction in (0.1, 0.3, 0.5, 0.8, 1.0)})
    modes: list[Probe] = [(probe, k) for probe in probes for k in (40, 160)]
    control = (buckets, vectors)
    if control not in modes:
        modes.append(control)
    timing: dict[Probe,list[float]] = {mode:[] for mode in modes}
    recall: dict[Probe,list[float]] = {mode:[] for mode in modes}
    short: dict[Probe, int] = dict.fromkeys(modes, 0)
    for i, (query, path) in enumerate(inputs):
        offset = i % len(modes)
        for key in modes[offset:]+modes[:offset]:
            start = time.perf_counter_ns()
            hits = rank(db, query, path, key[1], key[0])
            timing[key].append((time.perf_counter_ns() - start) / 1e6)
            recall[key].append(len(truth[i] & {p for p, _ in hits}) / len(truth[i]))
            short[key] += len(hits) < 10
    results = [
        {"buckets": probe, "candidates": k, "p50_ms": round(statistics.median(timing[probe, k]), 3),
         "recall": round(statistics.mean(recall[probe, k]), 4), "short": short[probe, k]}
        for probe, k in modes
    ]
    return {
        "live_vectors": vectors, "files_queried": len(inputs), "buckets": buckets,
        "flat_p50_ms": round(statistics.median(flat_timings), 3),
        "train_and_rebuild_ms": round(train_and_rebuild_ms, 2), "results": results,
    }


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--database", type=Path, required=True, help="Local flat mvec index.db to copy into RAM.")
    parser.add_argument("--extension", type=Path, required=True, help="Published Vec1 extension for this platform.")
    parser.add_argument("--queries", type=int, default=128, help="Cap on sampled files; one vector per file.")
    parser.add_argument("--output", type=Path, help="Optional JSON result destination.")
    args = parser.parse_args()
    if args.queries < 1:
        parser.error("--queries must be positive")
    with closing(sqlite3.connect(":memory:")) as db:
        snapshot(args.database, args.extension, db)
        report = replay(db, args.queries)
    payload = json.dumps(report, indent=2) + "\n"
    print(payload, end="")
    if args.output is not None:
        args.output.write_text(payload, encoding="utf-8")

if __name__ == "__main__":
    main()
