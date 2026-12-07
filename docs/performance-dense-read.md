# Dense MCP retrieval on a real source checkpoint

Rankings lease separate SQLite connections, rather than holding one shared
monitor for the full scan. SQLite uses one committed
[WAL snapshot](https://www.sqlite.org/isolation.html) per query, including
ranking and materializing result text. No query waits for other queries'
rankings to finish unless all reader leases are occupied. The queue awaits
capacity; each borrowed SQLite connection still executes synchronous local
reads ([provider behavior](https://learn.microsoft.com/dotnet/standard/data/sqlite/async)).
Result reuse still depends on the fully committed index revision. The short
cache lock is bypassed for first-use query vectors and is never held while
sampling or reading a snapshot.

The pool permits up to four readers within CPU affinity, with a lazy 512 KiB
pager target for each overflow connection. [Optional SQLite
mapping](https://sqlite.org/mmap.html) keeps the default at zero and limits
each ranking reader to 256 MiB of address space when enabled. Mappings share
file-backed pages; they can increase resident and proportional memory
accounting without growing anonymous heap allocations.

## Paired real-repository results

The benchmark uses local msync commit
381aab66426dff4629b7fbc5c717d1cce442d5b7, 25,184 live 256-dimensional
vectors, and Linux x64 Native AOT with four allowed CPUs. One binary builds
the flat and trained SQLite checkpoints, and all variants reopen independent
copies. Every row times 48 distinct MCP calls after eight warm-up calls;
dense calls are arranged into bursts of eight on one stdio adapter. Replays
compare full ordered path, chunk text and offsets. All digests match.
The fixture uses the same deterministic local embeddings for all variants;
it measures retrieval and delay, not model relevance.

| Same checkpoint, zero added HTTP delay | Prior p50/p95 | Four readers p50/p95 | Four readers + mmap p50/p95 | Requests/s (prior → readers → mapped) |
| --- | ---: | ---: | ---: | ---: |
| Flat exact, one at a time | 22.67 / 40.17 ms | 21.46 / 42.45 ms | 14.25 / 30.26 ms | 39.87 → 40.30 → 61.30 |
| Flat exact, eight concurrent | 98.90 / 203.32 ms | 47.50 / 82.59 ms | 32.52 / 58.78 ms | 44.15 → 107.08 → 148.85 |
| Exact on trained IVF, one at a time | 20.38 / 38.72 ms | 20.91 / 41.09 ms | 10.77 / 25.67 ms | 43.09 → 42.29 → 76.33 |
| Exact on trained IVF, eight concurrent | 103.93 / 188.70 ms | 52.29 / 96.52 ms | 28.37 / 45.79 ms | 46.25 → 99.43 → 180.82 |
| ANN, eight concurrent | 26.40 / 40.87 ms | 16.22 / 22.51 ms | 19.78 / 29.05 ms | 195.06 → 377.13 → 302.58 |

With 40 ms of added local provider delay and the same flat checkpoint,
the original 14f6dbd adapter, the prior candidate and this change give:

| Eight distinct exact requests on one MCP connection | p50 | p95 | Requests/s |
| --- | ---: | ---: | ---: |
| Original on-demand index | 312.63 ms | 561.23 ms | 14.22 |
| Prior candidate, concurrent MCP with one SQLite reader | 149.36 ms | 234.14 ms | 33.69 |
| Four SQLite readers | 97.83 ms | 130.60 ms | 64.28 |
| Four SQLite readers + 256 MiB per-reader mapping | 77.67 ms | 105.89 ms | 78.08 |

The four-reader default gives 4.52× original throughput in this provider
scenario, or 1.91× the prior candidate. Optional mapping gives 5.49× and
2.32×, respectively. At zero-provider-delay ANN in this run, mapping helps
single-query latency and the smaller default pager path has better dense
throughput. Use the configuration for the desired workload rather than
treating mapped reads as uniformly beneficial.

After eight-concurrent trained exact queries with zero added delay,
proportional set size (PSS) was 30.5 / 32.5 / 117.3 MiB for prior / pooled /
mapped. Anonymous PSS was 23.5 / 25.6 / 22.7 MiB. The mapped process reported
267.3 MiB RSS because separate reader mappings can account for the same
clean pages more than once. Thus the default pool adds about 2 MiB PSS while
mapping trades increased file residency for faster exact scans.

## Reproduce

~~~sh
taskset -c 10-13 python3 benchmarks/dense_repo.py \
  --binary prior=.temp/perf-real-final/publish/mvec \
  --binary original=.temp/on-demand.mC0AMY/publish-final/mvec \
  --flat-only original \
  --binary combined=.temp/cold-next/final/publish/mvec \
  --binary mapped=.temp/cold-next/final/publish/mvec --mmap mapped=268435456 \
  --samples 48 --rtt-ms 0 --output .temp/dense-retrieval.json
~~~

For the delay-bound run, use **--rtt-ms 40** and mark every label
**--flat-only LABEL**. Absolute latency depends on scheduling and storage
cache residency; the scratch JSON includes each sample and per-process
memory accounting. Integrated runs are recorded in
**.temp/dense-read/combined.json** and **.temp/dense-read/combined-40ms.json**.

## Same-prompt fanout

The [mixed editing and retrieval scheduler](performance-mixed.md) also
shares an in-flight ranking across requests for the same query vector,
hit limit, effective mode, payload shape, and committed revision. To
isolate this behavior, each fanout burst sent a different query repeated
sixteen times over one MCP adapter, with up to eight dispatches in flight.
The flat and trained SQLite checkpoints
held the same 25,184 live vectors. The baseline and candidate produced the
same full ranked result digests. Native AOT runs used four pinned CPUs,
zero added provider delay, and order baseline–candidate–candidate–baseline.
Each build served 256 measured requests per row, plus warmup. CPU and
ranking counts include warmup; wall latencies pool only timed requests.

| Workload | SQLite ranking executions | Daemon CPU seconds | MCP p50/p95 before → after |
|---|---:|---:|---:|
| Flat exact, 16 same requests | 75 → 18 | 1.95 → 0.65 | 40.33 / 82.42 → 36.77 / 59.68 ms |
| Trained index, exact, 16 same requests | 76 → 18 | 1.84 → 0.59 | 39.94 / 70.87 → 32.53 / 55.24 ms |
| Flat exact, eight distinct requests | 272 → 272 | 6.47 → 6.75 | 51.75 / 88.75 → 50.86 / 86.92 ms |
| Trained index, exact, eight distinct requests | 272 → 272 | 6.03 → 6.42 | 47.26 / 87.43 → 48.85 / 84.28 ms |

Both shared rows converged to one ranking per burst, using about one third
of the prior daemon CPU time and reducing end-to-end p95 by 22–28%. Distinct
queries still use independent rankings and had similar end-to-end latency;
daemon CPU increased by 4–6% in the distinct controls. The traced paired
diagnostic is `.temp/mixed-rank/paired-trace-v3.json`; the baseline counts
successful non-cache requests, and the candidate has an explicit rank
execution count. To replay fanout and its distinct-query controls, add
`--fanout 16 --samples 128` to the dense runner; add
`--telemetry ABSOLUTE_DIRECTORY` for execution, follower, and LRU hit counts.
