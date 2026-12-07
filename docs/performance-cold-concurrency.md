# Cold indexing and concurrent ranking

These are real-source Native AOT runs against the same MSYNC archive at
`381aab66426dff4629b7fbc5c717d1cce442d5b7`: 3,653 indexed files,
25,688 chunk references and 25,184 live unique vectors, 256 dimensions.
All provider traffic stays on loopback. The original executable is
`14f6dbd`; **prior** refers to the previous round's optimized and cached
release at `.temp/perf-real-final/publish/mvec`. **Final** refers to
`.temp/cold-next/final/publish/mvec`. Exact modes stay full precision;
hot retrieval compares an identical checkpoint, and all ordered hit
digests match.

## Cold first exact CLI search

Each row includes auto-start, reading the real files, all document and
query embeddings, durable index updates, and exact ranking and output.
The fixture adds 40 ms per HTTP response. The whole table uses the same
CPU affinity (14–15); rows are individual cold observations, while
the isolated phase comparisons below include reverse-order repeats.

| Variant | Document batch / workers | Document requests | First search |
| --- | ---: | ---: | ---: |
| Original defaults | 32 / serial | 895 | 75.10 s |
| Prior defaults | 32 / 4 | 800 | 29.27 s |
| Final defaults | 32 / 4 | 800 | **12.64 s** |
| Original with larger batch | 128 / serial | 311 | 47.94 s |
| Set-based + pipelined writer probe, larger batch | 128 / 4 | 205 | 10.64 s |
| Prior tuned | 128 / 8 | 205 | 16.05 s |
| Final tuned | 128 / 8 | 205 | **6.41 s** |

- Final defaults: **5.94×** vs. original defaults and **2.32×** vs. prior
  defaults.
- Final tuned: **11.72×** vs. original defaults (implementation plus
  configuration), **7.48×** vs. original at the same batch size, and
  **2.50×** vs. the prior executable at the identical tuned settings.
  The new and prior tuned configurations send identical input and request
  counts. Every cold run sends 25,184 document inputs.

The [set-based writer ablation](performance-store.md#set-based-activation-on-the-real-repository)
replaces per-vector virtual-table membership tests with an indexed SQL
set operation. At zero added delay this moved index-write time from
15.316 to 5.624 s (**2.72×**) and wall time from 20.707 to 10.748 s
(**1.93×**), in two alternating runs per variant on CPUs 2–5.
The [async pipeline ablation](performance-pipeline.md) on top of that
writer reduced a different pair with batch 128, four workers, and 40 ms
delay on CPUs 6–8 from 10.262 to 6.867 s (**1.49×**). Do not multiply
phase ratios taken from different workload configurations.

## Dense exact and ANN requests

The [dense read report](performance-dense-read.md) includes details on
the four-lane pool and measurement of shared file mappings.

Same checkpoints, eight distinct requests pipelined on one MCP connection,
48 measured responses per row, four CPU affinities (10–13). A ranking
response cache is not driving the result. The mmap variant uses
`[search] mmap_bytes = 268435456`, with default zero.

| Configuration and workload | p50 | p95 | Requests/s |
| --- | ---: | ---: | ---: |
| Prior flat exact, 0 ms | 98.90 ms | 203.32 ms | 44.15 |
| Final flat exact, 0 ms | 47.50 ms | 82.59 ms | 107.08 |
| Final flat exact + mmap, 0 ms | 32.52 ms | 58.78 ms | 148.85 |
| Prior trained exact, 0 ms | 103.93 ms | 188.70 ms | 46.25 |
| Final trained exact, 0 ms | 52.29 ms | 96.52 ms | 99.43 |
| Final trained exact + mmap, 0 ms | 28.37 ms | 45.79 ms | 180.82 |
| Original flat exact, 40 ms | 312.63 ms | 561.23 ms | 14.22 |
| Prior flat exact, 40 ms | 149.36 ms | 234.14 ms | 33.69 |
| Final flat exact, 40 ms | 97.83 ms | 130.60 ms | 64.28 |
| Final flat exact + mmap, 40 ms | 77.67 ms | 105.89 ms | 78.08 |

With one flat query at a time and 40 ms injected provider delay, original,
prior and final default medians were 64.38, 64.84 and 64.17 ms.
Default ANN x8 throughput is 195.06 → 377.13 requests/s at zero delay; on
this workload mmap reduces the final throughput to 302.58, so it remains
an explicit option for heavy exact scans. The trained exact burst's daemon
PSS was 30.5 → 32.5 MiB with the default pool, or 117.3 MiB with mmap.
Anonymous PSS for those runs was 23.5 → 25.6 → 22.7 MiB; mapped file
pages account for the remainder.

Ranking borrows a reader only after refresh and query embedding are
ready. One SQLite transaction fixes a complete committed view through
comparison, deduplication and hit materialization; the reader is returned
before reply serialization. Writer publication and cache invalidation
advance a revision independent of other ranking readers. Native end-to-end
tests hold one provider response while other queries and an edit reach
completion, then check ordered results for the same newly committed view.

An [isolated exact batching probe](performance-exact-residency.md) reached
**11.95×** for the local scoring and hit lookup of eight distinct queries
in one WAL snapshot, with bit-identical outputs. That probe reads Vec1's
private packed-block representation and is kept out of the shipped query
path. It is not a full-request latency result.

[Benchmark commands](../benchmarks/README.md#large-local-source-corpora).
Machine-readable runs are `.temp/cold-next/msync-controls-40.json`,
`.temp/cold-next/msync-final-default-40.json`,
`.temp/cold-next/msync-final-tuned-40.json`, and the two
`.temp/dense-read/combined*.json` files.
