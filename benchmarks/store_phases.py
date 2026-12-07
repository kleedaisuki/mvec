"""Measure grouped writes and exact/ANN search in SQLite in isolation."""
from __future__ import annotations

import argparse
import array
import json
import math
import platform
import random
import sqlite3
import statistics
import time
from pathlib import Path
from tempfile import TemporaryDirectory
from typing import TypeAlias

Row: TypeAlias = tuple[str, str, int, int, int, int, float]
SQLValue: TypeAlias = int | str | bytes
SCHEMA = """
CREATE TABLE files(path TEXT PRIMARY KEY,hash TEXT NOT NULL,recipe TEXT NOT NULL) WITHOUT ROWID;
CREATE TABLE embeddings(id INTEGER PRIMARY KEY,hash TEXT NOT NULL UNIQUE,text TEXT NOT NULL,vector BLOB NOT NULL);
CREATE TABLE chunks(
    path TEXT NOT NULL REFERENCES files(path) ON DELETE CASCADE,
    embedding INTEGER NOT NULL REFERENCES embeddings(id),
    start_offset INTEGER NOT NULL, end_offset INTEGER NOT NULL,
    start_line INTEGER NOT NULL, end_line INTEGER NOT NULL,
    PRIMARY KEY(path,start_offset)
) WITHOUT ROWID;
CREATE INDEX chunks_embedding ON chunks(embedding);
CREATE VIRTUAL TABLE vectors USING vec1(vector);
INSERT INTO vectors(cmd,arg) VALUES('rebuild','{"index":"flat","distance":"cos"}');
"""
EARLY_TEXT = """
WITH nearest AS MATERIALIZED ({source}),
ranked AS (
    SELECT c.path,e.text,c.start_offset,c.end_offset,c.start_line,c.end_line,n.d,
           row_number() OVER (PARTITION BY c.path ORDER BY n.d,c.start_offset) AS rank
    FROM nearest n JOIN chunks c ON c.embedding=n.rowid JOIN embeddings e ON e.id=n.rowid
)
SELECT path,text,start_offset,end_offset,start_line,end_line,d
FROM ranked WHERE rank=1 ORDER BY d,path LIMIT :k
"""
LATE_TEXT = """
WITH nearest AS MATERIALIZED ({source}),
ranked AS (
    SELECT c.path,n.rowid,c.start_offset,c.end_offset,c.start_line,c.end_line,n.d,
           row_number() OVER (PARTITION BY c.path ORDER BY n.d,c.start_offset) AS rank
    FROM nearest n CROSS JOIN chunks c ON c.embedding=n.rowid
),
hits AS MATERIALIZED (
    SELECT path,rowid,start_offset,end_offset,start_line,end_line,d
    FROM ranked WHERE rank=1 ORDER BY d,path LIMIT :k
)
SELECT h.path,e.text,h.start_offset,h.end_offset,h.start_line,h.end_line,h.d
FROM hits h JOIN embeddings e ON e.id=h.rowid ORDER BY h.d,h.path
"""
PACKED = "SELECT rowid, distance d FROM vectors(:vector,:opts)"
SCALAR = "SELECT rowid, vec1_cos_distance(:vector,vector) d FROM vectors ORDER BY d,rowid LIMIT :budget"
ACTIVATE = """
INSERT INTO vectors(rowid,vector) SELECT id,vector FROM embeddings
WHERE id=? AND NOT EXISTS (SELECT 1 FROM vectors WHERE rowid=?)
"""
TRAIN = """
WITH sample AS MATERIALIZED (SELECT rowid AS id FROM vectors LIMIT :size)
INSERT INTO vectors(cmd,arg)
SELECT 'rebuild', vec1_train(e.vector,:options)
FROM sample CROSS JOIN embeddings e ON e.id=sample.id
"""
REFERENCE = """
WITH scored AS MATERIALIZED (
    SELECT id, vec1_cos_distance(:vector,vector) AS d FROM embeddings
)
SELECT c.path,min(s.d) FROM scored s JOIN chunks c ON c.embedding=s.id GROUP BY c.path
"""
SAMPLE_ORDER = "((rowid * 2654435761) & 4294967295)"
SAMPLE_VEC1 = f"SELECT vector FROM vectors ORDER BY {SAMPLE_ORDER} LIMIT :size"
SAMPLE_CACHE = f"""
WITH sample AS MATERIALIZED (SELECT rowid AS id FROM vectors ORDER BY {SAMPLE_ORDER} LIMIT :size)
SELECT e.vector FROM sample CROSS JOIN embeddings e ON e.id=sample.id
"""
EXAMPLE = "  size_t result = buffer.read(data, size);\n" * 28


def connect(path: Path, extension: Path) -> sqlite3.Connection:
    db = sqlite3.connect(path)
    db.enable_load_extension(True)
    db.load_extension(str(extension))
    db.execute("PRAGMA journal_mode=WAL")
    db.execute("PRAGMA foreign_keys=ON")
    db.executescript(SCHEMA)
    return db


def vector(seed: random.Random, width: int, tight: bool) -> bytes:
    values = [seed.gauss(0, 0.01 if tight else 1.0) for _ in range(width)]
    if tight:
        values[0] += 1
    norm = math.sqrt(sum(x * x for x in values))
    return array.array("f", (x / norm for x in values)).tobytes()


def posix_bytes_written() -> int | None:
    proc = Path("/proc/self/io")
    if not proc.is_file():
        return None
    return next(int(line.split()[1]) for line in proc.read_text().splitlines() if line.startswith("write_bytes:"))


def seeded_embeddings(db: sqlite3.Connection, vectors: list[bytes]) -> None:
    with db:
        db.executemany("INSERT INTO embeddings VALUES(?,?,?,?)", (
            (i, str(i), EXAMPLE, v) for i, v in enumerate(vectors, 1)
        ))


def write(db: sqlite3.Connection, files: int, chunks: int, group: int) -> None:
    for window in range(0, files, group):
        with db:
            for index in range(window, min(window + group, files)):
                path = f"project/src/{index:06}.cc"
                db.execute("INSERT INTO files VALUES(?,?,?)", (path, path, "line-v1"))
                for c in range(chunks):
                    i = index * chunks + c + 1
                    db.execute("INSERT INTO chunks VALUES(?,?,?,?,?,?)", (path, i, c * 1800, c * 1800 + 1800, c, c + 1))
                    db.execute(ACTIVATE, (i, i))


def writer(path: Path, extension: Path, files: int, chunks: int, group: int, vectors: list[bytes]) -> tuple[float, int | None]:
    db = connect(path, extension)
    try:
        seeded_embeddings(db, vectors)
        db.execute("PRAGMA wal_checkpoint(TRUNCATE)").fetchall()
        before = posix_bytes_written()
        start = time.perf_counter_ns()
        write(db, files, chunks, group)
        elapsed = (time.perf_counter_ns() - start) / 1e6
        after = posix_bytes_written()
        assert db.execute("SELECT count(*) FROM vectors").fetchone()[0] == files * chunks
        return elapsed, after - before if after is not None and before is not None else None
    finally:
        db.close()


def query(db: sqlite3.Connection, sql: str, ann: bool, v: bytes, k: int, maximum: int) -> list[Row]:
    budget = 4 * k if ann else k
    probe = "0.10" if ann else "128"
    while True:
        params: dict[str, SQLValue] = {
            "vector": v, "k": k, "budget": budget, "opts": f'{{"K":{budget},"nprobe":{probe}}}',
        }
        rows: list[Row] = db.execute(sql, params).fetchall()
        if len(rows) >= k or ann or budget >= maximum:
            return rows
        budget = min(maximum, budget * 2)


def time_search(db: sqlite3.Connection, sql: str, ann: bool, v: bytes, k: int, rounds: int, maximum: int) -> tuple[float, list[Row]]:
    results = query(db, sql, ann, v, k, maximum)
    durations: list[float] = []
    for _ in range(rounds):
        start = time.perf_counter_ns()
        current = query(db, sql, ann, v, k, maximum)
        durations.append((time.perf_counter_ns() - start) / 1e6)
        assert current == results
    return statistics.median(durations), results


def time_sample(db: sqlite3.Connection, sql: str, size: int, rounds: int) -> tuple[float, list[tuple[bytes]]]:
    reference = db.execute(sql, {"size": size}).fetchall()
    durations: list[float] = []
    for _ in range(rounds):
        start = time.perf_counter_ns()
        vectors = db.execute(sql, {"size": size}).fetchall()
        durations.append((time.perf_counter_ns() - start) / 1e6)
        assert vectors == reference
    return statistics.median(durations), reference


def verify_exact(db: sqlite3.Connection, rows: list[Row], v: bytes, k: int) -> None:
    best: dict[str, float] = dict(db.execute(REFERENCE, {"vector": v}).fetchall())
    assert len({row[0] for row in rows}) == len(rows)
    assert [row[6] for row in rows] == sorted(best.values())[:k], "exact search returned suboptimal file scores"
    assert all(best[row[0]] == row[6] for row in rows), "exact search returned a suboptimal chunk"


def train(db: sqlite3.Connection, sample: int) -> None:
    options = json.dumps({"nbucket": min(32, max(2, sample // 4)), "distance": "cos", "quantizer": "none"})
    with db:
        db.execute(TRAIN, {"size": sample, "options": options})


def verify_cutoff_ties(path: Path, extension: Path) -> None:
    db = connect(path, extension)
    try:
        seed = random.Random(37)
        v = array.array("f", [1.0] + [0.0] * 15).tobytes()
        seeded_embeddings(db, [v] * 24 + [vector(seed, 16, False) for _ in range(72)])
        write(db, 96, 1, 16)
        train(db, 96)
        a = query(db, EARLY_TEXT.format(source=SCALAR), False, v, 10, 96)
        b = query(db, LATE_TEXT.format(source=PACKED), False, v, 10, 96)
        verify_exact(db, a, v, 10)
        verify_exact(db, b, v, 10)
    finally:
        db.close()


def search_phase(path: Path, extension: Path, files: int, chunks: int, dims: int, clustered: int, rounds: int, k: int) -> dict[str, float]:
    db = connect(path, extension)
    try:
        seed = random.Random(7)
        count = files * chunks
        seeded_embeddings(db, [vector(seed, dims, f < clustered) for f in range(files) for _ in range(chunks)])
        write(db, files, chunks, 128)
        v = array.array("f", [1.0] + [0.0] * (dims - 1)).tobytes()

        before_flat, a = time_search(db, EARLY_TEXT.format(source=PACKED), False, v, k, rounds, count)
        after_flat, b = time_search(db, LATE_TEXT.format(source=PACKED), False, v, k, rounds, count)
        assert a == b, "late materialization changed flat hits"

        sample = min(count, 3200)
        sample_before, old_vectors = time_sample(db, SAMPLE_VEC1, sample, rounds)
        sample_after, new_vectors = time_sample(db, SAMPLE_CACHE, sample, rounds)
        assert old_vectors == new_vectors, "training sampler changed the vector payloads"

        train(db, sample)
        before_exact, a = time_search(db, EARLY_TEXT.format(source=SCALAR), False, v, k, rounds, count)
        after_exact, b = time_search(db, LATE_TEXT.format(source=PACKED), False, v, k, rounds, count)
        # Both routes use the identical full-precision cosine kernel. For exact
        # cutoff ties the underlying Vec1 heap may select a different rowid.
        assert [x[6] for x in a] == [x[6] for x in b], "packed exact changed score ranks"
        verify_exact(db, b, v, k)

        before_ann, a = time_search(db, EARLY_TEXT.format(source=PACKED), True, v, k, rounds, count)
        after_ann, b = time_search(db, LATE_TEXT.format(source=PACKED), True, v, k, rounds, count)
        assert a == b, "late materialization changed ANN hits"
        return {
            "flat_before_ms": before_flat, "flat_after_ms": after_flat,
            "trained_exact_before_ms": before_exact, "trained_exact_after_ms": after_exact,
            "ann_before_ms": before_ann, "ann_after_ms": after_ann,
            "training_sample_before_ms": sample_before, "training_sample_after_ms": sample_after,
        }
    finally:
        db.close()


def main() -> None:
    p = argparse.ArgumentParser(description=__doc__)
    p.add_argument("--extension", required=True, type=Path, help="published vec1 shared library")
    p.add_argument("--scratch", type=Path, default=Path(".temp"))
    p.add_argument("--search-files", type=int, default=580)
    p.add_argument("--search-chunks", type=int, default=16)
    p.add_argument("--search-dims", type=int, default=256)
    p.add_argument("--clustered-files", type=int, default=12)
    p.add_argument("--search-rounds", type=int, default=18)
    p.add_argument("--top-k", type=int, default=10)
    p.add_argument("--write-files", type=int, default=1280)
    p.add_argument("--write-chunks", type=int, default=2)
    p.add_argument("--write-dims", type=int, default=1024)
    p.add_argument("--write-rounds", type=int, default=5)
    p.add_argument("--scenario", choices=("all", "search", "write"), default="all")
    args = p.parse_args()
    if min(args.search_files, args.search_chunks, args.search_rounds, args.top_k,
           args.write_files, args.write_chunks, args.write_rounds) < 1:
        p.error("file counts, chunk counts, rounds and top-k must be positive")
    if args.search_files * args.search_chunks < 8:
        p.error("the search fixture needs at least eight vectors to train an IVF index")
    if min(args.search_dims, args.write_dims) < 2 or max(args.search_dims, args.write_dims) > 4096:
        p.error("Vec1 vector dimensions must be between 2 and 4096")
    args.scratch.mkdir(parents=True, exist_ok=True)
    extension = args.extension.resolve(strict=True)
    result: dict[str, object] = {
        "platform": platform.platform(),
        "sqlite": sqlite3.sqlite_version,
        "workload": {k: v for k, v in vars(args).items() if k not in {"scratch", "extension"}},
    }
    with TemporaryDirectory(prefix="store-phases-", dir=args.scratch) as root:
        path = Path(root)
        if args.scenario != "write":
            result["search"] = search_phase(path / "search.db", extension, args.search_files, args.search_chunks,
                                            args.search_dims, args.clustered_files, args.search_rounds, args.top_k)
            verify_cutoff_ties(path / "ties.db", extension)
        if args.scenario != "search":
            seed = random.Random(23)
            vectors = [vector(seed, args.write_dims, False) for _ in range(args.write_files * args.write_chunks)]
            writes: dict[int, dict[str, float | None]] = {}
            for group in (1, 16, 32, 128):
                samples = [
                    writer(path / f"writer-{group}-{round_}.db", extension, args.write_files, args.write_chunks, group, vectors)
                    for round_ in range(args.write_rounds)
                ]
                sizes = [size for _, size in samples if size is not None]
                writes[group] = {
                    "median_ms": statistics.median(t for t, _ in samples),
                    "median_process_write_bytes": statistics.median(sizes) if sizes else None,
                }
            result["write"] = writes
    print(json.dumps(result, indent=2))


if __name__ == "__main__":
    main()
