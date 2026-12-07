# Cold refresh pipeline: real-repository ablation

The indexer keeps one SQLite writer while rolling the configured number of
document-provider requests. A completed request frees a slot before its
embedding-cache write. Once a file group's successful embeddings are committed,
the next group starts its HTTP requests while the current group publishes
validated file versions. At most two existing-size staged groups are retained;
the HTTP concurrency setting bounds requests, and the writer consumes one
completed response at a time. A failing HTTP request stops refilling slots
and lets active successful responses reach the cache. An abandoned prefetched
group is cancelled and observed before the refresh returns.

The watcher still only records changes. Search and shutdown remain the
triggers; each file snapshot is rechecked before it is published. The search
uses the committed index only after the requested refresh completes. This
preserves the single-writer / snapshot-reader split of
[SQLite WAL](https://www.sqlite.org/wal.html). Completion-based refill uses
the same execution model described by
[.NET's async task completion documentation](https://learn.microsoft.com/en-us/dotnet/csharp/asynchronous-programming/start-multiple-async-tasks-and-process-them-as-they-complete).

## Paired observations

Native AOT binaries indexed the full local MSYNC commit
`381aab66426dff4629b7fbc5c717d1cce442d5b7` on pinned CPUs 6–8 with
256 dimensions, batch limit 128, four document workers and an added 40 ms
per loopback HTTP response. Timing starts at CLI search process launch
against a fresh copy. Each binary was run twice, using ABAB for the
standalone pipeline and ABBA when isolating the pipeline on top of
set-based SQLite writes.

| Variant pair | Before observations | After observations | Median gain |
| --- | ---: | ---: | ---: |
| Prior writer, pipeline only | 18.543 / 18.903 s | 15.930 / 15.254 s | **1.20×** |
| Set-based writer, pipeline only | 10.310 / 10.214 s | 6.738 / 6.996 s | **1.49×** |

All observations sent the same **205 document HTTP requests**, **25,184
document inputs** and **one query input**, and produced the identical
ordered hit digest. Median daemon peak RSS was 88.14 → 93.59 MB for
the standalone pair and 95.98 → 100.47 MB for the set-based pair. This
measures wall time from overlap, not a reduction in embedding bill,
read consistency, or ranking work. It also does not substitute for the
full workload comparison against the older `14f6dbd` baseline.

In the new pipeline's native journey, the partial-wave failure fixture
verifies that a successful provider reply is retained and a retry asks
only for the failed input.

Use the [real-repository runner](../benchmarks/README.md#large-local-source-corpora)
with `--batch-size 128 --dimensions 256 --rtt-ms 40`, adding two labels
per published binary to preserve the alternating order. Raw measurements
are `.temp/async-pipe.vvwJdF/msync-128-40.json` and
`.temp/async-bulk.j2Rnhs/msync-128-40.json`.
