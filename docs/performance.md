# Native AOT performance: on-demand baseline vs. instrumented candidate

The reference executable is local main at `14f6dbd`, which already includes
deferred indexing. Both variants were Linux x64 Native AOT builds using
.NET 11.0.100. Measurements used the actual CLI, stdio MCP adapter, project
daemon, HTTP client, SQLite WAL, and Vec1. The provider was an isolated
loopback service: fixed added response delays model latency without
claiming a real provider's throughput, billing, or model quality.
Timing runs have telemetry disabled. Treat ratios as scenario-specific,
not as a single throughput multiplier applicable to other workloads.

[Reproduction and workload definitions](../benchmarks/README.md) ·
[Isolated SQLite and Vec1 phases](performance-store.md) ·
[Local request telemetry](telemetry.md)

## Results by workload

| Workload | Representative result | Where to reproduce it |
| --- | --- | --- |
| Agents editing and searching together | Warm exploration: **315.15 → 25.58 ms p50**, **24.50 → 265.25 searches/s** with snapshot exploration and fresh verification. The first verification response saw its own save or a later version in **180/192** checks. | [Same-agent workload](performance-mixed.md#same-agents-writing-and-searching) |
| Local edit to a large file | **1,436.50 → 98.59 ms p50** with stable chunking and a two-input provider limit; **209.48 → 96.36 ms** at the default limit. | [Incremental and partial updates](performance-incremental.md) |
| Cold real-repository indexing | **75.10 → 12.64 s** using defaults, or **6.41 s** with the candidate's tuned batch/parallelism settings. | [Cold refresh and concurrent reads](performance-cold-concurrency.md) |
| Dense exact ranking | **14.22 → 64.28 searches/s** across eight concurrent readers on real source, with 40 ms of simulated provider delay. | [Dense retrieval](performance-dense-read.md) |
| Exact search against the same trained index | **28.26×** on MSYNC and **79.18×** on kernel headers; full ordered results match in those controls. | [Real corpora](performance-real-corpora.md) |

These are separate controlled comparisons with different reference builds
and workload costs; use the linked report for each baseline and method.

## What changed

| Work | Mechanism |
| --- | --- |
| Cold activation | Back off the connect poll from 2 ms rather than always waiting 40 ms after launch. Re-arm the short interval when launching a replacement. |
| Unchanged-file reconciliation | Use one indexed-hash snapshot, stream directory entries, and compare the raw hash before decoding. The existing UTF-8/UTF-16, chunk and offset semantics stay in place. |
| Changed-file indexing | Stage bounded groups, deduplicate document inputs, overlap up to four provider batches and batch SQLite commits. Verify the raw file version again after I/O. |
| Query and refresh | Cache bounded exact-query vectors and share in-flight misses. On a dirty search, execute independent query and document embedding concurrently; retrieval still waits for the committed index. |
| Vec1 and result transport | Explicit exact search against IVF traverses all packed full-precision buckets. Train from sampled live IDs, fetch text only for winning rows, and omit it in compact mode. |
| MCP | Accept up to eight tool calls per stdio connection. Responses retain JSON-RPC IDs; EOF drains admitted calls. |
| Retired history and summaries | Bound inactive document embedding payload separately from live vectors, reclaim free pages on fresh databases, and serve already-linked exact summary hits through the read connection. |

## End-to-end results

| Workload | Baseline p50 | Candidate p50 | Baseline p95 → candidate p95 | Result |
| --- | ---: | ---: | ---: | --- |
| MCP queries, explicit exact on the **same trained 9,336-vector** index, 256 dimensions (`n=24`) | 316.81 ms | 11.52 ms | 351.50 → 12.99 ms | **27.50× faster**; ordered hits match. |
| MCP ANN on that index and model (`n=24`) | 5.48 ms | 7.19 ms | 6.50 → 8.98 ms | Same ordered hits; both recall@10 = 0.34 for the fixture. The paired wall-clock run showed a small absolute slowdown. |
| Full agent session: cold MCP, 36 searches, 12-edit burst and follow-ups, 20 ms added delay (six fresh sessions) | 1,523.31 ms | 539.02 ms | 1,576.38 → 580.92 ms | **2.83× faster**; identical ranked payload, 36 → 14 query inputs per session. |
| Eight distinct concurrent searches on one MCP connection, added 20 ms delay (`n=40`) | 119.22 ms | 41.33 ms | 219.04 → 59.05 ms | **2.88× faster**; throughput 35.94 → 153.51 requests/s (**4.27×**). |
| Warm repeated MCP query, added 80 ms provider delay (`n=40`) | 87.34 ms | 4.83 ms | 92.00 → 5.46 ms | **18.08× faster**; 40 → 0 timed query inputs after priming. |
| Warm different MCP query, added 80 ms (`n=40`) | 86.40 ms | 86.08 ms | 89.99 → 89.25 ms | One provider request remains on the critical path. |
| Fresh identical query from eight adapters, five waves, added 80 ms (`n=40`) | 102.41 ms | 103.68 ms | 121.16 → 117.12 ms | **40 → 5 query inputs** with unchanged warmup and approximately the same caller latency. |
| Edit then distinct CLI search, added 80 ms (`n=40`) | 192.14 ms | 110.25 ms | 196.94 → 117.96 ms | **1.74× faster**; the same candidate with overlap disabled was 190.62 ms p50. |
| Edit then distinct CLI search, added 0 ms (`n=100`) | 27.80 ms | 27.96 ms | 33.15 → 34.85 ms | Nearly flat p50; tail was 1.70 ms higher. |
| Small repo cold CLI activation and search, added 0 ms (`n=5`) | 348.00 ms | 196.89 ms | 356.28 → 232.70 ms | **1.77× faster**. |
| Reopen CLI with eight edits made while offline, added 0 ms (`n=5`) | 113.60 ms | 85.96 ms | 122.97 → 93.52 ms | **1.32× faster**. |
| Compact MCP top 100, added 0 ms (`n=40`) | 23.96 ms | 15.03 ms | 34.37 → 25.77 ms | **1.59× faster**; same locations. |
| Linked exact summary via persistent MCP (82,799-byte source, `n=100`, local cache) | 2.98 ms | 1.90 ms | 7.66 → 6.87 ms | **1.57× faster**; in a separate syscall check, 10 → 0 writable WAL opens on 10 hits. |

The standalone first-search probe indexes 1,200 approximately 950-byte files,
one chunk per file, 32-dimensional vectors, 40 ms added provider delay, and
three samples per variant. Both baseline and candidate use the same batch
limit in each row:

| Batch limit / worker count | Baseline first search | Candidate | Document HTTP calls |
| --- | ---: | ---: | ---: |
| 32 / candidate serial | 8,309 ms | 3,718 ms | 75 → 38 |
| 32 / candidate four workers (default) | 8,309 ms | 1,026 ms (**8.10×**) | 75 → 38 |
| 64 / candidate four workers | 8,265 ms | 731 ms (**11.31×**) | 75 → 19 |

All rows embed the same 1,200 inputs. In the 32-entry case the first search
following daemon restart took 200.5 → 70.7 ms and the reopen process peak
RSS was 32,336 → 26,316 KiB (18.6% lower).

The full agent session kept 135 document inputs per session; document HTTP
batches fell from eight to six. For the ANN latency discrepancy, a second
A/B/A run replayed the same trained snapshot after equal restarts and used
120 warm calls on 1,886 vectors at 256 dimensions. Baseline A/candidate/
baseline replay gave p50 **5.12 / 4.73 / 4.75 ms** and p95 **7.48 / 8.42 /
6.73 ms**, with identical ranked output. This did not reproduce the larger
run's median difference; the ANN tail is more variable than its local
retrieval phase. The p95s from five or six cold/session samples describe
the slowest observed run, not a population percentile estimate.

The final default matrix (1,886 embeddings at 1,024 dimensions) also
measured exact-on-IVF **102.93 → 10.88 ms**, ANN **5.21 → 5.04 ms**
(p95 **8.14 → 5.97 ms**), flat exact **10.77 → 10.31 ms**, and a fresh
index and ANN train **5.49 → 2.21 s** (single build per variant). ANN
replay used the same checkpoint and produced identical ranks and recall.

## Space and I/O

- **Bounded rewrite history:** 48 successive full rewrites of a draft in a
  two-file project with 27 live 1,024-dimensional vectors. Checkpointed
  SQLite bytes: baseline **8,228,864**; default 8 MiB history budget
  **8,282,112** (the fixture does not exhaust it); with a deliberately tuned
  64 KiB history budget **430,080** (**19.13× smaller**). The tuned live
  database plus WAL was about 5.0 MB before shutdown, so the 19.13× ratio
  applies to the checkpointed database only. All variants keep the same
  live-vector count and the current draft. Upgraded non-auto-vacuum
  databases reuse free pages without physically shrinking during updates.
- **Unchanged reconciliation microprobe:** 250 C# files, about 15 KiB each,
  11 warm iterations, in-process read/hash/check only. Median managed
  allocation per scan was **15,696,488 → 180,040 bytes** (**87.18×
  less**); one controlled run measured 112.9 → 26.6 ms. Differential
  comparison against the baseline covered 450 encoding, newline, control
  character and chunk-boundary cases. This allocation figure is not RSS.
- **Grouped SQLite commits:** 1,280 files with two vectors each at 1,024
  dimensions, five isolated runs; **1,448.32 → 382.86 ms** and
  **78,934,016 → 24,805,376 bytes** of process-accounted writes. The
  comprehensive paired active database sizes stayed nearly flat. Some
  larger runs had higher serving RSS with the extra query cache and
  parallel work; the reopen RSS reduction does not generalize to all cases.

## Interpreting 10×

Exact-on-IVF and repeated queries with an added 80 ms provider delay cross 10× at the
client boundary. A tuned cold-index case also crosses it, and tuned retired
history crosses it for checkpointed bytes. Distinct warm calls keep their
provider work, a mixed research session includes both fixed and removable
costs, and ANN and ordinary flat search are distinct from the explicit
exact-on-IVF path. Use the individual timing, provider and footprint
measurements to decide which optimization applies to a particular project.

## Reading the critical path

In the final Native AOT capture, all 50 measured client records joined to
their daemon records. One edited-file search took **98.43 ms inside the
CLI** (external process startup excluded). The daemon spent **86.21 ms**
waiting for a one-document refresh, including **81.54 ms** on its document
embedding. The query embedding took **83.05 ms** concurrently, then SQLite
search took **2.39 ms**. Adding the two embedding durations would roughly
double count remote waiting time. The shared IDs and monotonic phase
durations establish the overlap independently of the A/B results.

## Deployment: Native AOT vs. self-contained ReadyToRun

Keep the current [Native AOT](https://learn.microsoft.com/dotnet/core/deploying/native-aot/)
release. Both variants bundle the .NET runtime components they need. The tested
[ReadyToRun](https://learn.microsoft.com/dotnet/core/deploying/ready-to-run)
(R2R) variant ships CoreCLR and keeps tiered JIT available; Native AOT compiles
managed code to a native image before deployment. mvec's CLI and MCP adapter
launch the same executable on demand, so the release format affects short-lived
clients as well as a daemon that retires after 900 seconds of inactivity by
default.

The comparison uses mvec `36846ff` and .NET SDK 11.0.100 on a Debian 13 Linux
x64 VM with affinity to four vCPUs. Both Release builds load byte-identical
SQLite and Vec1 libraries and have the same provider traffic and ordered
search-result digests.
The R2R build uses ordinary, untrimmed, directory-based publication with
default tiered compilation. Summing the publish-directory file lengths,
excluding `.dbg` and `.pdb`, gives 10.98 MiB in three files for Native AOT and
84.64 MiB in 208 files for R2R.

| Workload | Native AOT p50 | ReadyToRun p50 |
| --- | ---: | ---: |
| Short-lived CLI, `--help` | 9.1–9.2 ms | 47.7–49.3 ms |
| First exact CLI search on a fresh small project | 145–166 ms | 618–625 ms |
| First exact CLI search after daemon restart, committed index | 71–72 ms | 529–530 ms |
| Fresh CLI process, daemon already serving | 21.2–21.6 ms | 145.7–146.5 ms |
| Existing MCP connection, distinct queries | 4.8–4.9 ms | 5.7–6.2 ms |
| Existing MCP connection, repeated cached query | 2.1–2.2 ms | 3.0–3.8 ms |
| Existing MCP connection, flat exact over 1,392 vectors | 4.9–5.1 ms | 7.1–8.0 ms |

Ranges span run medians in the two binary orders. Each order has 15 projects
per cold case and 160 samples per listed short-lived or warm case.

A daemon-only replay held the Native AOT MCP adapter and the committed
1,392-vector index fixed, changing only the launched `__daemon` image
(four restarts per variant in ABBA order, repeated twice). A Python Unix-socket
client polled at 1 ms intervals and timed launch through the first successful
`status`, before any timed search. Each daemon then handled one first search,
256 distinct warm-up queries, and 128 measured distinct queries through the
same adapter. All ordered result digests matched.

| Daemon-only replay | Native AOT | ReadyToRun |
| --- | ---: | ---: |
| Launch through first successful `status`, p50 | 29.3 ms | 239.8 ms |
| First exact search after `status`, p50 | 61.3 ms | 101.6 ms |
| Warm distinct exact search, pooled p50 / p95 | 4.70 / 6.12 ms | 6.53 / 8.82 ms |
| Daemon proportional set size (PSS), median after queries | 27.0 MiB | 69.5 MiB |
| Daemon anonymous PSS, median after queries | 18.8 MiB | 22.2 MiB |

These are whole-runtime comparisons, not attribution of the differences to
JIT alone. Most of the observed PSS gap is outside anonymous memory. CoreCLR
remains useful as a diagnostic build for managed heap inspection or for
dependencies that require runtime code generation.

```bash
mkdir -p .temp/deployment
dotnet publish src/Mvec/Mvec.csproj -c Release -r linux-x64 -o .temp/deployment/aot
dotnet publish src/Mvec/Mvec.csproj -c Release -r linux-x64 --self-contained true \
  -p:PublishAot=false -p:PublishReadyToRun=true -o .temp/deployment/r2r
taskset -c 4-7 python3 benchmarks/run.py \
  --binary aot=.temp/deployment/aot/mvec --binary r2r=.temp/deployment/r2r/mvec \
  --samples 160 --cold-samples 15 --cold-files 48 --files 1200 --dimensions 256 \
  --case cli_startup --case cold_cli --case reopen_cli --case warm_cli \
  --case warm_mcp_distinct --case warm_mcp_repeat --case pipeline_mcp_distinct \
  --case large_flat_exact --output .temp/deployment/forward.json
```

Repeat with the binary order swapped. This is process-cold activation with
ordinary OS page-cache reuse and a deterministic loopback embedding provider
at zero added delay. Real provider latency and large, first-time indexing
increase the amount of work shared by both variants.

## CLI and service release

The [ignore-aware discovery measurements](performance-discovery.md) compare
file scope within one candidate as well as against the previous release.
The [HTTP transport ablation](performance-http.md) separates startup cost
from the rest of the feature set and records a persistent HTTP replay.

The following legacy-scope comparison keeps corpus coverage and embedding
traffic constant. It uses Native AOT with .NET SDK 11.0.100 on Forge
(Linux x64), four allowed vCPUs, a deterministic loopback provider, and
two orders of the old `36846ff` and final candidates. Execute the
[standard benchmark runner](../benchmarks/README.md#beforeafter) with
`--samples 160 --cold-samples 15 --cold-files 48 --files 1200 --dimensions 256`
and the cases below. Ranges are run medians, not confidence intervals.

| Workload | Previous p50 | Final p50 |
| --- | ---: | ---: |
| CLI help (`cli_startup`) | 8.83–9.18 ms | 9.75–10.47 ms |
| First search on an unindexed small repo (`cold_cli`) | 168–171 ms | 177–185 ms |
| First search after reopening a committed index (`reopen_cli`) | 70.0–72.1 ms | 73.4–76.3 ms |
| Warm distinct MCP queries (`warm_mcp_distinct`) | 5.14–5.56 ms | 4.93–5.31 ms |
| Warm burst of eight MCP queries (`pipeline_mcp_distinct`) | 13.92–14.55 ms | 14.04–14.79 ms |
| Warm flat exact search (`large_flat_exact`) | 5.23–5.26 ms | 5.11–5.33 ms |

Both orders returned the same ranked output in every search case. The direct
Kestrel approach lowers the earlier full Web Host's CLI startup cost and
retains the single-flight launcher, project index and local IPC fast path.
The release image still grows from 9.18 to 11.42 MiB (stripped executable
only), with an observable cost on CLI startup and on the small cold/reopen
fixtures. Ignore-aware projects can avoid substantially more work when
generated trees are present. Warm ranking and pipeline timings overlap.

Two paired `real_repo.py --share-flat --stage reopen --stage warm --samples
48 --rtt-ms 0` runs reused checkpoints on the MSYNC archive at
`381aab66426dff4629b7fbc5c717d1cce442d5b7` with two allowed vCPUs. Warm
distinct exact MCP medians ranged from 21.19–23.16 ms (previous) to
21.08–22.13 ms (final), with identical ranked output in both orders. Single
reopen observations ranged from 443.9–444.1 ms (previous) to 447–510 ms (final);
these describe observed startup variance and do not establish an isolated cause.
