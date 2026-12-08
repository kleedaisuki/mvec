# Exact search: mapping, resident vectors, and batch scoring

These are separate read-path probes, not claims about cold indexing or total
agent-session latency. The corpus is the
[real MSYNC checkpoint](performance-msync.md) at commit
`381aab66426dff4629b7fbc5c717d1cce442d5b7`: 25,184 live 256-dimensional
vectors, with a 135,565,312-byte checkpointed flat SQLite index. Trials ran
on the same Linux x64 host pinned to CPUs 0–1. All probes selected one best
chunk per file, with query limit 10. The Native AOT experiment uses the
preceding candidate at `.temp/perf-real-final/publish/mvec` and an isolated
copy with one reader PRAGMA changed.

## Reader mapping

The only daemon A/B change was `PRAGMA mmap_size=268435456` on the read
connection, not the writer. Both binaries replayed 11 distinct, real MCP
prompts against the same flat checkpoint. Results matched in rank, path,
offsets and text. Timings include client transport and the loopback
embedding provider.

| Added provider latency | p50 default → mapped | p95 default → mapped |
|---|---:|---:|
| 0 ms | 22.46 → 12.99 ms | 29.94 → 19.67 ms |
| 40 ms | 70.68 → 57.48 ms | 77.78 → 79.29 ms |

A separate direct SQLite control used 48 paired distinct inputs.
Increasing the page cache from 2 MiB to 8, 32, or 64 MiB changed median
full lookup from 17.26 ms to 15.67, 15.80, and 17.12 ms respectively.
Read mapping of 64 MiB gave 13.30 ms; 256 MiB gave 7.83 ms. All ranked
values matched. The whole-program zero-delay test observed daemon RSS
70.0 → 88.6 MB, with anonymous RSS 48.7 → 18.7 MB. Mapped file pages
contribute to RSS and can be shared across reader connections; these are
not heap allocations or a count of physical pages charged exclusively
to the daemon. A mapping limit controls address space, not residency.
[SQLite's mmap implementation](https://www.sqlite.org/mmap.html) explains
the distinction and its fallback to ordinary reads.

## Full, unquantized vector comparisons in groups of eight

First, a resident-array prototype read the live vectors once from the
committed `embeddings` and `chunks` tables. On 48 paired queries, using
the vendored Vec1 AVX2 cosine routine and the normal distinct-file SQL
ranking, default SQLite p50 was **15.57 ms**, 256 MiB reader mapping
**7.22 ms**, and resident exact search **4.72 ms**. All scored results
matched bit-for-bit. The resident snapshot consumed about 26 MB and
cost 136 ms to construct in that run. Recreating it after routine edits
would cost much more than an ordinary query.

Next, an isolated native prototype evaluated eight queries per block
load. Each query kept its own top-vector candidates. It retained 20
raw candidates to cover the ordinary first widening of a top-10
distinct-file query; the experimental harness verified the normal
distinct-file results and retained the ordinary full scan fallback
when widening past 20. A further variant read and scored each packed
block inside the same SQLite WAL read transaction, without keeping
a second copy outside SQLite. Coroutines, network calls and client
rendering are outside these probes; the timings include grouping by
file and fetching the result payloads.

| Real snapshot, local burst of eight distinct queries | p50 | p95 |
|---|---:|---:|
| SQLite, serial independent scans | 161.95 ms | 191.67 ms |
| SQLite with mapping, serial independent scans | 75.88 ms | 90.03 ms |
| Resident vectors, serial independent scans | 37.76 ms | 57.60 ms |
| Resident vectors, native batch of eight | 9.79 ms | 21.35 ms |
| SQLite packed blocks, one native batch of eight | **13.55 ms** | **23.64 ms** |

Across 24 measured bursts, all 192 returned path, offset, text and
distance records matched bit-for-bit in all five modes; no query
required widening beyond the 20 prefetched candidates. SIMD computes
the same floating-point fused multiply-add sequence for each dot
product and uses an identical cosine calculation. The resident and
SQLite batch8 gains are **16.53×** and **11.95×** at p50 against the
serial local control. These are local burst ratios, not delivered
daemon/client or end-to-end ratios. The prototype was limited to the
host's AVX2 path, unquantized vectors and dimensions divisible by eight.

The no-duplicate-arena approach is the more promising design if batch
scoring is added: collect naturally queued exact requests after their
refresh barrier, hold one committed snapshot through candidate and
payload selection, release it before formatting responses, and keep
the ordinary query path for singleton or unsupported requests. The
experimental aggregate parses the current Vec1 shadow block format;
production should put that logic in Vec1's query engine, where
format/model checks can be shared. It also needs tests for active
concurrent updates, tied cutoffs and other SIMD architectures.

Raw experiment artifacts and isolated scripts:
`.temp/exact-snapshot/sql.log`, `resident.log`, `batch-sqlite.log`,
and `mmap-daemon-{0,40}.json`. The real-repository daemon pairs use
`benchmarks/real_repo.py --share-flat --stage warm --batch-size 128
--dimensions 256`, with RTT 0 or 40 ms and the two isolated binaries.

## Large-corpus, four-reader control

A follow-up on the [NYTimes replay fixture](performance-dynamic.md#data-and-setup)
used 289,761 live 256-dimensional vectors in 353 SQLite BLOBs
(297,878,544 vector-block bytes). The experimental extension reused Vec1's
flat iterator and heap, and fed multiple queries from a single block load.
All candidates and the application's distinct-file SQL projection ran in
one SQLite WAL read transaction. This preserves the existing index as the
sole source of truth.

The original batch prototype's heap picked different row IDs at the exact
distance cutoff on three of the first eight NYTimes queries. The shared
Vec1 heap and scan order preserved both scores and file identities in the
follow-up. The extension also matched 540 SQLite-ranked query results
in focused checks across five dimensions, batch sizes 1–8, equal-distance
ties, 32/64-bit row IDs, and a writer commit while a reader held an old
snapshot. The SIMD fused path shares Vec1's exact AVX2 reduction for widths
divisible by eight; other widths and architectures use Vec1's ordinary
scorer while sharing the index scan. A rebuild from flat cosine to flat L2
returned the explicit unsupported-model signal.

The tie phenomenon changes the interpretation of recall by a small amount
in this workload. As a secondary diagnostic on the earlier 192-query
NYTimes daemon replay, rescore all returned files with exact Vec1 cosine and
admit alternate paths with the same score as the exact tenth result. This
raises mean HNSW recall versus exact from 91.67% to 92.34%, with p05
remaining 60%. The ordinary file-ID metric keeps its original meaning.
The scoring diagnostic is `.temp/vec1-exact-frontier/tie_recall.py`.

A local pilot compared serial scans, four independent simultaneous
readers, and one batch of four. It used the same fixture, 48 timed held-out
queries, the same extension, late text fetching and the same mapping
setting in each row. Numbers are medians for the **whole four-query
group**, in milliseconds; the VM was also running other experiments, so
these quantify the direction of the trade-off rather than an isolated
daemon latency or throughput estimate.

| Mapping | Four serial scans | Four independent readers | One batch scan |
|---|---:|---:|---:|
| Off | 843.30 | 330.11 | 231.47 |
| 1 GiB | 346.82 | 134.42 | 104.95 |

All 48 measured queries agreed on file identity, offsets, text and exact
distance. The fair comparisons with independent readers were about **1.43×**
without mapping and **1.28×** with mapping. The serial comparison
illustrates memory reuse; independent readers represent the existing
daemon's concurrent path. These results favor keeping the batch kernel
and SQL entry point experimental: the gain has to cover the time to form
an organic batch and carry its requests through a common snapshot, and
the current product already supports independent readers.

The scratch code and logs live under `.temp/vec1-exact-frontier`:
`vec1-batch.patch`, `batch_contract.py`, `paired_batch.py`, and
`paired.log`. A managed integration would group only ready exact requests
with the same initial candidate budget and compatible reader policy.
It would project each result in the pinned snapshot and use the ordinary
exact widening path for requests with too few distinct files. IVF-trained
indexes also require preserving query-specific bucket ordering at tied
cutoffs; the experiment supports the flat cosine model.
