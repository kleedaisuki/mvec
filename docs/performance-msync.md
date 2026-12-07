# Real repository performance: msync

The corpus is the full Git archive of the local msync compiler/runtime repository
at `381aab66426dff4629b7fbc5c717d1cce442d5b7`: **3,657 regular files,
44,256,606 bytes**. The first complete index contained **3,653 files,
25,688 chunks, and 25,184 live unique vectors** in all variants. The benchmark
uses an immutable Git revision, excluding local working-tree edits. Temporary
copies receive benchmark indexes and the controlled edit workload.

Published Linux x64 Native AOT binaries run the real CLI, MCP, daemon,
loopback HTTP and SQLite/Vec1 pipeline. The comparison is `14f6dbd`
against the previous round's optimized binary (`publish-v3`).
The loopback service supplies deterministic 256-dimensional vectors and adds
40 ms per response. File selection and the 1,800-character chunk target are
the same across variants. Natural-language prompts cover compiler binding,
LLVM ORC, dominator updates, checkpoints, path conversion and other areas of
the actual project. The mock provider controls throughput and reproducibility;
these measurements do not measure semantic model relevance or paid API usage.

## End-to-end results

The table uses a request batch limit of 128 for both binaries. The optimized
binary uses its default four document workers except in the marked eight-worker
ablation. Cold first search, reopen, and initial training have one observation
per variant. The warm and incremental search rows each use 12 MCP or CLI
observations. Timing excludes copying the Git archive and checkpoint teardown.

| Workload | Baseline | Optimized, four workers | Ratio |
| --- | ---: | ---: | ---: |
| Cold CLI first exact search | 38.10 s | 19.92 s | 1.91× |
| Cold CLI first exact search, tuned eight workers | 38.10 s | 17.16 s | 2.22× |
| First exact search after an unchanged daemon restart | 1,196.19 ms | 475.23 ms | 2.52× |
| Warm identical MCP query, p50 | 69.74 ms | 22.82 ms | 3.06× |
| Edit a real compiler source then search, p50 | 131.15 ms | 94.04 ms | 1.39× |
| Reconcile and train the already indexed repository | 5.91 s | 2.19 s | 2.70× |
| Shared IVF checkpoint, explicit exact MCP query, p50 | 1,875.76 ms | 66.37 ms | **28.26×** |
| Shared IVF checkpoint, explicit exact MCP query, observed max | 2,126.02 ms | 73.10 ms | **29.08×** |
| Shared IVF checkpoint, ANN MCP query, p50 | 49.67 ms | 48.17 ms | 1.03× |

Both warmed retrieval modes use the baseline's trained SQLite checkpoint, with
matching ordered file/offset/text digests. The same-code checkpoint removes
independently fitted clusters as a confounder. Training wall time is measured
separately on each variant's flat index; those model fits are not compared as
ranked answers. Both binaries embed the same 25,184 document inputs at cold
start; the optimized binary sends 205 document requests rather than 311.
Unchanged reopen and training do not re-embed documents. In the repeated query
test the baseline sends 12 query inputs and the optimized build sends zero
after priming. With distinct natural-language questions, typical warm latency
stays around 65–66 ms on this fixture, including the 40 ms artificial delay.

The checkpointed flat index remains about **129 MiB** in both builds
(135,389,184 vs. 135,565,312 bytes). This is an active real repository, so the
retired-history limit is not a reduction of live storage. The exact-on-IVF
hot path crosses 10× at the actual MCP boundary; the full fresh indexing
pipeline and unchanged restart remain below that target.

A separate cold-only pair used the default batch limit of 32 and kept the
optimized build's default four workers: **66.36 → 28.78 s (2.31×)**, with
895 → 800 document HTTP calls and unchanged inputs and ranked output. This
pair ran on CPUs 14–15 rather than the 128-batch run's CPUs 6–9, so treat
each pair as its own comparison rather than estimating a batch-size
multiplier by dividing across them.

## Repeated search after memoizing a committed result

The initial optimized build still took 22.82 ms at p50 on this repository
for an identical warm query, even with no provider call. The remaining work
was a full local flat search. The result cache reuses the ranked response
only for an already cached/shared query vector, search options, and the same
committed index revision. The single index writer advances an odd/even
revision across transactional commit; a concurrent WAL read is never cached
as a stable snapshot. Mode, top-k, and text projection are part of the key.
The LRU keeps at most 32 entries and accounts at most 2 MiB of retained
payload. There is no on-disk state for these results.

On the same msync commit, all three binaries reopened the same flat index
state under the same options. Timings are for 48 MCP requests per variant
after two priming calls, with the same added 40 ms per provider response
and traces disabled. Ranked file, offset and text digests match for all 48
responses, and reopening did not send document inputs.

| Warm identical MCP query | p50 | p95 | Timed query inputs |
| --- | ---: | ---: | ---: |
| Original baseline `14f6dbd` | 62.56 ms | 66.82 ms | 48 |
| Prior optimized build, query-vector cache only | 22.90 ms | 27.15 ms | 0 |
| Current build, query-vector and ranked-result caches | **2.77 ms** | **3.61 ms** | 0 |

This is **22.58×** at p50 and **18.51×** at p95 relative to the original.
The incremental p50 gain relative to the prior optimized build is **8.26×**,
with zero provider inputs in both. The result cache therefore removes local
search work beyond savings from query-vector reuse.

## Reproduce

Use the [local source corpus instructions](../benchmarks/README.md#large-local-source-corpora)
with the exact commit and settings above. The raw report for this run is
`.temp/real-msync-paired.json`, with default cold timings in
`.temp/real-msync-default32.json`. Use `--share-flat --stage reopen --stage repeat
--samples 48` to reproduce the three-way comparison that emitted
`.temp/real-result-cache/msync-warm-repeat.json`. The real-repository runner validates
committed index status and expected changed-chunk retrieval separately from
the result digests used for uncontrolled natural-language prompts.
