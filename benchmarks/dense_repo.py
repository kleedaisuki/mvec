#!/usr/bin/env python3
"""Replay distinct MCP queries against identical local source checkpoints."""

from __future__ import annotations

import argparse
import json
import shutil
import time
from pathlib import Path
from tempfile import TemporaryDirectory

from real_repo import NATURAL_QUERIES, Options, archive, configure, git
from run import (
    ROOT,
    Json,
    LoopbackProvider,
    Mcp,
    Project,
    Sample,
    Variant,
    counter_delta,
    digest_results,
    host,
    provider,
    require,
    summarize,
)

WORKLOADS = (("flat", "exact"), ("ann", "exact"), ("ann", "ann"))


def enable_ann(project: Project) -> None:
    config = project.state / "config.toml"
    text = config.read_text(encoding="utf-8").replace('mode = "exact"', 'mode = "ann"')
    config.write_text(text, encoding="utf-8")


def footprint(project: Project) -> dict[str, int]:
    result = project.footprint()
    try:
        for line in (
            Path(f"/proc/{project.pid()}/smaps_rollup")
            .read_text(encoding="utf-8")
            .splitlines()
        ):
            field, _, value = line.partition(":")
            if field in ("Pss", "Pss_Anon", "Pss_File"):
                result[field.lower() + "_bytes"] = int(value.split()[0]) * 1024
    except OSError:
        pass
    return result


def measure_bursts(
    mcp: Mcp,
    fixture: LoopbackProvider,
    mode: str,
    width: int,
    count: int,
    *,
    fanout: bool = False,
) -> Json:
    def prompt(index: int, warmup: bool = False) -> str:
        if fanout:
            burst = index // width
            return f"{NATURAL_QUERIES[burst % len(NATURAL_QUERIES)]} (shared {'warmup' if warmup else 'query'} {burst})"
        return f"{NATURAL_QUERIES[index % len(NATURAL_QUERIES)]} ({'warmup' if warmup else 'query'} {width}-{index})"

    for offset in range(0, 8, width):
        mcp.pipeline(
            [prompt(i, warmup=True) for i in range(offset, min(offset + width, 8))],
            mode=mode,
        )
    queries = [prompt(i) for i in range(count)]
    before = fixture.snapshot()
    start = time.perf_counter_ns()
    results: list[tuple[float, Json]] = []
    for offset in range(0, count, width):
        results.extend(mcp.pipeline(queries[offset : offset + width], mode=mode))
    return summarize(
        Sample(
            [elapsed for elapsed, _ in results],
            (time.perf_counter_ns() - start) / 1e6,
            counter_delta(before, fixture.snapshot()),
            digest_results([result for _, result in results]),
        )
    )


def build_checkpoints(seed: Project, root: Path) -> Json:
    try:
        seed.search("Find the main compiler entry point")
        status = seed.run("status")
        seed.stop()
        shutil.copyfile(seed.state / "index.db", root / "flat.sqlite")
        enable_ann(seed)
        seed.search("Where does code generation begin?", mode="ann")
        require(seed.run("status")["mode"] == "ann", "Expected a trained checkpoint")
        seed.stop()
        shutil.copyfile(seed.state / "index.db", root / "ann.sqlite")
        return status
    finally:
        seed.stop()


def variant_from(spec: str) -> Variant:
    label, separator, path = spec.partition("=")
    require(
        bool(
            label.isascii()
            and all(char.isalnum() or char in "-_" for char in label)
            and label
            and separator
            and path
        ),
        "Use --binary LABEL=PATH",
    )
    return Variant(label, Path(path).resolve(strict=True))


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--repo", type=Path, default=Path.home() / "msync")
    parser.add_argument(
        "--revision", default="381aab66426dff4629b7fbc5c717d1cce442d5b7"
    )
    parser.add_argument(
        "--binary",
        required=True,
        action="append",
        metavar="LABEL=PATH",
        help="First binary builds the shared checkpoints",
    )
    parser.add_argument(
        "--flat-only",
        action="append",
        default=[],
        metavar="LABEL",
        help="Skip trained probes for older binaries with unusually slow scalar exact retrieval",
    )
    parser.add_argument(
        "--mmap",
        action="append",
        default=[],
        metavar="LABEL=BYTES",
        help="Set the per-reader SQLite mapping budget for binaries supporting search.mmap_bytes",
    )
    parser.add_argument("--dimensions", default=256, type=int)
    parser.add_argument("--rtt-ms", default=0.0, type=float)
    parser.add_argument("--samples", default=48, type=int)
    parser.add_argument("--width", default=8, type=int)
    parser.add_argument(
        "--fanout",
        type=int,
        default=0,
        help="Also replay one novel identical prompt per burst of this many requests (2–16)",
    )
    parser.add_argument(
        "--telemetry", type=Path, help="Save per-variant mvec traces on a diagnostic run"
    )
    parser.add_argument("--output", type=Path, required=True)
    args = parser.parse_args()
    variants = [variant_from(spec) for spec in args.binary]
    labels = {variant.label for variant in variants}
    require(
        len(variants) >= 2 and len(labels) == len(variants),
        "Provide at least two binaries with distinct labels",
    )
    mappings: dict[str, int] = {}
    for spec in args.mmap:
        name, sep, value = spec.partition("=")
        require(
            bool(
                sep and name in labels and value.isdigit() and int(value) <= 268_435_456
            ),
            "Use --mmap LABEL=BYTES (0..268435456)",
        )
        mappings[name] = int(value)
    require(
        1 <= args.dimensions <= 16384
        and args.rtt_ms >= 0
        and args.samples > 0
        and 2 <= args.width <= 8
        and (args.fanout == 0 or 2 <= args.fanout <= 16),
        "Invalid fixture dimensions, provider delay, sample count or burst width",
    )
    repo = args.repo.resolve(strict=True)
    revision = (
        git(repo, "rev-parse", "--verify", f"{args.revision}^{{commit}}")
        .decode()
        .strip()
    )
    opts = Options(
        repo,
        revision,
        args.dimensions,
        128,
        args.rtt_ms,
        args.samples,
        frozenset(),
        NATURAL_QUERIES,
        "",
        args.telemetry.resolve() if args.telemetry is not None else None,
        False,
    )
    output: Path = args.output.resolve()
    output.parent.mkdir(exist_ok=True, parents=True)
    scratch = ROOT / ".temp"
    scratch.mkdir(exist_ok=True)
    measurements: dict[str, dict[str, Json]] = {}
    with (
        TemporaryDirectory(prefix="dense", dir=scratch) as directory,
        provider(args.rtt_ms) as fixture,
    ):
        root = Path(directory)
        source = root / "source"
        archive(repo, revision, source)
        status = build_checkpoints(
            configure(variants[0], root / "seed", source, fixture, opts), root
        )
        references: dict[str, object] = {}
        for variant in variants:
            samples: dict[str, Json] = {}
            measurements[variant.label] = samples
            for setup, mode in WORKLOADS:
                if setup == "ann" and variant.label in args.flat_only:
                    continue
                label = f"{setup}_{mode}"
                instance = configure(
                    variant, root / f"{variant.label}-{label}", source, fixture, opts
                )
                try:
                    if setup == "ann":
                        enable_ann(instance)
                    if variant.label in mappings:
                        config = instance.state / "config.toml"
                        text = config.read_text(encoding="utf-8")
                        config.write_text(
                            text.replace(
                                "[search]",
                                f"[search]\nmmap_bytes = {mappings[variant.label]}",
                                1,
                            ),
                            encoding="utf-8",
                        )
                    shutil.copyfile(
                        root / f"{setup}.sqlite", instance.state / "index.db"
                    )
                    instance.search("warm control", mode=mode)
                    mcp = Mcp(instance)
                    try:
                        bursts = [(1, False), (args.width, False)]
                        if args.fanout:
                            bursts.append((args.fanout, True))
                        for width, fanout in bursts:
                            key = f"{label}{'_fanout' if fanout else ''}_x{width}"
                            measured = measure_bursts(
                                mcp,
                                fixture,
                                mode,
                                width,
                                args.samples,
                                fanout=fanout,
                            )
                            digest = measured["result_digest"]
                            require(
                                references.setdefault(key, digest) == digest,
                                f"Ranked result changed: {variant.label}/{key}",
                            )
                            measured["footprint"] = footprint(instance)
                            samples[key] = measured
                            print(
                                f"{variant.label:16} {key:18} p50={measured['median_ms']:.2f}ms "
                                f"p95={measured['p95_ms']:.2f}ms qps={measured['operations_per_second']:.2f}",
                                flush=True,
                            )
                    finally:
                        mcp.close()
                finally:
                    instance.stop()
            report: Json = {
                "schema_version": 1,
                "host": host(),
                "corpus_git_sha": revision,
                "index_status": status,
                "dimensions": args.dimensions,
                "rtt_ms": args.rtt_ms,
                "mmap_bytes": mappings,
                "measurements": measurements,
                "ranked_digests_match": True,
            }
            output.write_text(json.dumps(report, indent=2) + "\n", encoding="utf-8")


if __name__ == "__main__":
    main()
