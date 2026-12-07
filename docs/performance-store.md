# SQLite and Vec1 phase measurements

This table isolates store work. See the [benchmark suite](../benchmarks/README.md)
for full native CLI/MCP measurements, including daemon startup and embedding
provider latency.

| Store workload | Baseline median | Candidate median | Change |
| --- | ---: | ---: | ---: |
| Exact search on trained, unquantized IVF | 1,285.99 ms | 10.44 ms | 123.2× |
| Exact search on a flat index | 12.10 ms | 12.12 ms | roughly equal |
| ANN search with limited probes | 1.21 ms | 1.08 ms | 1.12× |
| Fetch the ANN training sample | 566.67 ms | 23.89 ms | 23.7× |
| Commit index rows, one vs. 32 files per transaction | 1,448.32 ms | 382.86 ms | 3.78× |
| Kernel-accounted write bytes for those commits | 75.28 MiB | 23.66 MiB | 3.18× fewer |

## What changes

- The exact override on a trained index scans all IVF buckets through the
  [packed Vec1 query path](https://www.sqlite.org/vec1doc.html). The previously
  trained models use full-precision vectors and at most 128 buckets. The
  scalar path fetched individual vectors through the virtual table, requiring
  a rowid-to-packed-block lookup and copying each vector before scoring it.
  The packed scan still evaluates all vectors with the same cosine kernel.
  At an exact score tie at the cutoff, any equally scored file is valid; the
  probe checks the optimal score multiset and the best score per returned file.
- The ranking sort carries locations and vector IDs, then fetches text only
  for the selected files. Compact clients use the same ranking and skip the
  text lookup and IPC payload entirely.
- Training picks a uniformly random sample of live rowids in SQLite and reads
  their original vectors directly from the embedding cache. This moves the
  fetch after sampling and replaces the virtual-table extraction with one
  ordinary rowid lookup. The table measures the sample fetch, not k-means.
- The indexer rechecks the input hashes before replacing a finite set of files.
  The store reuses statements across the group and updates file versions,
  locations, and live vector references atomically in one transaction. In the
  same probe 128-file commits took 384.58 ms, so the 32-file cap keeps the
  observed latency gain with a smaller interval between recheck and commit.

## Reproduce

```sh
python3 benchmarks/store_phases.py --extension .temp/publish/vec1.so \
  --scenario search --search-rounds 7
python3 benchmarks/store_phases.py --extension .temp/publish/vec1.so \
  --scenario write --write-rounds 5
```

Measured on Linux x64 with Python SQLite 3.53.1 and the vendored Vec1 shared
object. Search uses a 580-file, 9,280-vector 256-dimensional fixture, with
clustered chunks that can force candidate expansion for top-10 distinct files.
The fitted model is shared across paired query timings. The sampler uses the
same deterministic pseudo-random rowid selection in both implementations and
checks the vector samples byte-for-byte. The write phase commits 1,280 files
with two 1,024-dimensional chunks each; embeddings are preloaded and the WAL
is checkpointed before timing. Byte counts are process write bytes from
`/proc/self/io`, not SSD traffic or database file size. The script emits JSON
and also checks exact results against a scalar all-files reference, including
a separate fixture deliberately tied at the cutoff.

## Real-repository cold write ablation

On the local `msync` checkout at `381aab66426dff4629b7fbc5c717d1cce442d5b7`,
an isolated Native AOT candidate reused one SQLite transaction and parameterized
insert for all successful embedding replies in each concurrent request wave.
The existing implementation commits one transaction per reply. Both runs
indexed 3,653 real files with 25,184 document inputs and 800 HTTP batches,
using 256 dimensions, batches of 32, four workers, and a loopback provider
with zero added delay. Two alternating runs per binary (ABBA), on Linux x64
with affinity to CPUs 2–5, returned identical ranked results.

| Metric | Per reply | Per wave |
| --- | ---: | ---: |
| Embedding-cache transactions | 800 | 212 |
| Cold-first exact search, median | 18.72 s | 19.58 s |
| Refresh index-write phase, median | 13.64 s | 14.35 s |
| Daemon write bytes (`/proc/<pid>/io`) | 521,699,328 | 458,711,040 |
| Daemon write syscalls | 241,261 | 227,571 |

Coalescing reduced write bytes by 12.1%, but did not demonstrate a cold
latency improvement; it is not part of the production changes. The two
candidate wall times were 21.04 s and 18.13 s. This test kept durability
settings fixed and verified that when one provider request failed, successful
siblings still populated the cache while the failed file group stayed
unpublished. The remaining cold write phase includes file and chunk
replacement and Vec1 maintenance, in addition to storing embedding replies.

## Set-based activation on the real repository

The prior optimized implementation submitted one Vec1 rowid existence query
per distinct incoming vector. A rowid lookup enters Vec1's virtual-table
filter and prepares a shadow-table query even when the row is absent, the
common case while building a fresh index. The set-based writer stages file
and chunk locations in connection-local temporary tables. Before modifying
any chunk references, an indexed lookup in the ordinary `chunks` table
identifies embeddings transitioning from no live references to at least
one. It inserts only those vectors into Vec1, in embedding ID order.
Set-based retirement uses the updated references. The path versions,
rankable vector membership and history still commit together, with no
new persisted schema or journal setting. Small updates keep the existing
per-file path.

An ABBA replay compared the previous Native AOT binary with the isolated
set-based candidate on `msync` commit `381aab6`. Both sides used the same
full Git snapshot, CPUs 2–5, 256 dimensions, a request batch of 32, four
workers, zero injected provider delay, and local telemetry enabled.

| Metric | Prior writer | Set-based writer |
| --- | ---: | ---: |
| First exact search, two-run median | 20.707 s | 10.748 s (**1.93×**) |
| Refresh index-write phase, two-run median | 15.316 s | 5.624 s (**2.72×**) |
| Checkpointed index bytes | 135,581,696 | 134,860,800 |
| Daemon peak RSS range | 86.6–87.4 MB | 86.0–98.8 MB |

Both binaries indexed 3,653 files, 25,688 chunk references and 25,184 live
vectors; each made 800 document HTTP requests. All four ranked response
digests matched. The individual baseline times were 21.361 s and 20.053 s;
the candidate times were 10.951 s and 10.545 s. Raw reports and telemetry
are in `.temp/bulk-store/msync-zero.json`,
`.temp/bulk-store/msync-zero-ba.json`, `.temp/bulk-store/trace` and
`.temp/bulk-store/trace-ba`.

An additional isolated run split the write phase without changing code
on the measured path other than trace labels. At 10.10 s wall time it
spent 3.93 s committing provider replies to the embedding cache, 1.29 s
replacing file/chunk references and live Vec1 vectors, and 0.34 s
rechecking file versions. That identifies embedding persistence as the
largest remaining measured write stage on this fixture. The split trace
is in `.temp/bulk-store/trace-phases`.

## Positional chunk deltas

The established chunk key is `(path, start_offset)`. For a single
edited file, the writer merges the old and new ordered offsets. An
unchanged hash and location leaves the chunk row and its Vec1 membership
intact, an unchanged hash with new line metadata updates just the
location, and changed or missing keys are upserted or removed. Newly
referenced vectors become live, and a removed vector is retired only
after its last reference across all paths is gone. The file fingerprint,
chunk locations, Vec1 membership and history still publish in one WAL
transaction. The persisted schema and old line chunking format stay the
same.

An isolated native A/B shared one flat checkpoint of real `msync`
(`381aab6`) across the prior executable and the delta-only candidate. Each
variant edited `src/Msync.Compiler/Syntax/Parser.cs` 12 times with
legacy chunking, pinning CPUs 2–5, using 256 dimensions and zero added
loopback delay. Ranked hit digests were identical. Both variants sent 23
document inputs and 12 query inputs.

| Metric | Whole-file replacement | Positional delta |
| --- | ---: | ---: |
| Edit-to-search wall p50 | 51.56 ms | 48.20 ms |
| Refresh p50 | 11.112 ms | 9.397 ms |
| Index write p50, including provider-result persistence | 7.363 ms | 5.393 ms |
| Committed chunk rows touched per equal-width edit | 54 (27 deletes and 27 inserts) | 1 |

Ten revisions kept later positions and changed exactly one chunk row.
The first insertion and the transition to a two-digit marker shifted
most position keys, so the sparse writer changed 53 rows. Durable SQL
work and wall-clock latency are different metrics: an index transaction,
provider round trips and exact search still remain. Raw paired data and
per-refresh counters are at `.temp/local-delta/parser-edit.json` and
`.temp/local-delta/trace`.

Multi-file replacements with existing paths use the same positional
identity in the staged SQL. The writer builds a temporary position index
only when splicing existing versions, deletes absent offsets, and upserts
only differing rows. Cold groups of new paths and move batches use the
original set-based replacement. A 12-file fixed-width burst over 256
existing chunk references kept 244 chunk rows and changed 12. The
five-sample real-repository comparison with a cached query and zero
added HTTP delay measured 50.62 → 51.31 ms edit-to-search p50 and
569,344 → 524,288 daemon-written bytes; the ranked digests matched.
Bytes are Linux process I/O accounting, not physical storage writes.
See `.temp/increment-bench/paired-multi-v2.json`.

The isolated experiment that diverted one very large shifted file back
to staged whole-file replacement did not show an end-to-end benefit.
Five stable-chunking edits to the real 428 KiB vendored LLVM
`ValueTracking.cpp`, with four inputs per request and 40 ms loopback
delay, gave 95.18 → 96.56 ms wall p50 and 15.71 → 14.40 ms median index
write. The production writer therefore uses the straightforward
single-file positional path for this case. Raw data:
`.temp/local-delta/wide-llvm.json`.
