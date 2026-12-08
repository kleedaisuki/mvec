#!/usr/bin/env python3
"""Bound live mixed-query recall without reads on the timed request path."""

from __future__ import annotations

import argparse
import hashlib
import json
import statistics
from pathlib import Path
from typing import cast

import h5py  # type: ignore[import-untyped]
import numpy as np
from dynamic_compare import Replay, assert_matched, load
from dynamic_search import Corpus, index_from_path, load_corpus, percentile, sanitize
from run import Json, object_from, require

Score = tuple[float, int]


def possible_exact_files(
    unchanged: dict[int, float], edited: dict[int, tuple[float, float]], k: int
) -> tuple[set[int], set[int]]:
    scores = unchanged | {file: scores[0] for file, scores in edited.items()}
    # A higher cosine and then a smaller path ID rank first. Fixture paths sort by ID.
    best: dict[int, Score] = {
        file: (max(score, edited.get(file, (score, score))[1]), -file) for file, score in scores.items()
    }
    worst: dict[int, Score] = {
        file: (min(score, edited.get(file, (score, score))[1]), -file) for file, score in scores.items()
    }
    guaranteed = {
        file
        for file, score in worst.items()
        if sum(other != file and bound > score for other, bound in best.items()) < k
    }
    possible = {
        file
        for file, score in best.items()
        if sum(other != file and bound > score for other, bound in worst.items()) < k
    }
    return guaranteed, possible


def heldout_neighbors(corpus: Corpus, count: int, seed: int) -> list[list[int]]:
    with h5py.File(corpus.source, "r") as source:
        require(corpus.size == source["train"].shape[0], "Use the full public training corpus")
        _, tests = sanitize(np.asarray(source["test"], dtype=np.float32))
        choices = np.sort(np.random.default_rng(seed).choice(len(tests), size=count, replace=False))
        return cast(list[list[int]], source["neighbors"][tests[choices]].tolist())


def summarize(reference: Replay, candidate: Replay, source: Path) -> Json:
    assert_matched(reference, candidate)
    mixed = object_from(candidate.case["mixed"])
    publication = object_from(mixed.get("publication_observer", {}))
    require(bool(publication), "Enable the publication observer for the candidate run")
    edits = cast(list[Json], publication["edit_windows"])
    windows = cast(list[Json], publication["request_windows"])
    ranks = cast(list[list[int]], mixed["ranked_file_ids"])
    settings = object_from(candidate.result["settings"])
    queries, warmup, k, seed, chunks = (
        cast(int, settings[key]) for key in ("queries", "warmup", "top_k", "seed", "chunks_per_file")
    )
    count = queries + warmup + 1
    offset = warmup + 1
    with source.open("rb") as stream:
        digest = hashlib.file_digest(stream, "sha256").hexdigest()
    require(digest == candidate.result["dataset_sha256"], "The supplied public dataset must match the measured fixture")
    corpus = load_corpus(source, 0, count, k, seed, chunks)
    require(
        corpus.skipped_vectors == 0, "This offline oracle currently requires a full corpus without invalid train rows"
    )
    require(len(windows) == len(ranks) == len(reference.ranks) == queries, "The ranks and timing windows must match")
    neighbors = heldout_neighbors(corpus, count, seed)
    changed = {index_from_path(cast(str, edit["path"])): edit for edit in edits}
    ids = list(changed)
    edited_rows = [row for file in ids for row in corpus.file_rows(file)]
    starts = np.cumsum([0, *(len(corpus.file_rows(file)) for file in ids[:-1])])
    old_vectors = corpus.vectors[edited_rows]
    new_vectors = corpus.vectors[(np.asarray(edited_rows) + 991) % corpus.size]

    recalls_low, recalls_high = [], []
    request_bounds = []
    for i, (found, window, known_exact) in enumerate(zip(ranks, windows, reference.ranks, strict=True), offset):
        query = corpus.queries[i]
        unchanged: dict[int, float] = {}
        for row in neighbors[i]:
            file = row // chunks
            if row >= 0 and file not in changed and file not in unchanged:
                unchanged[file] = float(corpus.vectors[row] @ query)
        require(len(unchanged) >= k, f"Insufficient public unchanged neighbors for query {i}")
        old_scores = np.maximum.reduceat([float(row @ query) for row in old_vectors], starts)
        new_scores = np.maximum.reduceat([float(row @ query) for row in new_vectors], starts)
        old = unchanged | dict(zip(ids, map(float, old_scores), strict=True))
        before = sorted(old, key=lambda row: (-old[row], row))[:k]
        require(set(before) == set(known_exact), f"Geometric reference disagrees with prior exact on query {i}")

        bounded: dict[int, tuple[float, float]] = {}
        uncertain = 0
        started = cast(float, window["started_ms"])
        replied = cast(float, window["reply_ms"])
        for file, earlier, later in zip(ids, map(float, old_scores), map(float, new_scores), strict=True):
            event = changed[file]
            committed_by = cast(float | None, event["committed_by_ms"])
            if committed_by is not None and committed_by <= started:
                bounded[file] = later, later
            elif cast(float, event["committed_after_ms"]) >= replied:
                bounded[file] = earlier, earlier
            else:
                bounded[file] = earlier, later
                uncertain += 1
        must, may = possible_exact_files(unchanged, bounded, k)
        observed = set(found)
        low = max(len(must & observed), k - len(may - observed)) / k
        high = min(len(may & observed), k - len(must - observed)) / k
        recalls_low.append(low)
        recalls_high.append(high)
        request_bounds.append(
            {
                "request_id": window["request_id"],
                "uncertain_edits": uncertain,
                "recall_lower": low,
                "recall_upper": high,
            }
        )
    return {
        "queries": queries,
        "validated_pre_edit_exact": queries,
        "mean_recall_lower": statistics.mean(recalls_low),
        "mean_recall_upper": statistics.mean(recalls_high),
        "p05_recall_lower": percentile(recalls_low, 0.05),
        "p05_recall_upper": percentile(recalls_high, 0.05),
        "requests": request_bounds,
    }


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--dataset", type=Path, required=True)
    parser.add_argument("--reference", required=True, metavar="DIRECTORY:CASE")
    parser.add_argument("--candidate", required=True, metavar="DIRECTORY:CASE")
    parser.add_argument("--output", type=Path)
    args = parser.parse_args()
    result = json.dumps(summarize(load(args.reference), load(args.candidate), args.dataset), indent=2) + "\n"
    if args.output is not None:
        args.output.write_text(result, encoding="utf-8")
    print(result, end="")


if __name__ == "__main__":
    main()
