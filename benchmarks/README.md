# Performance experiments

`run.py` drives published mvec binaries through the real CLI and MCP stdio
interfaces. It measures Linux wall-clock latency and throughput, counts HTTP
provider traffic, and captures daemon RSS/high-water RSS and SQLite state
size. Its only dependencies are Python 3.11+, Git, and the published
executables with their adjacent native libraries. It needs no credentials.
An in-process HTTP fixture listens on loopback. It returns deterministic dense
vectors with realistic JSON shape, never invokes a real service, and does not
estimate token cost or semantic relevance.

For a local recall diagnostic on actual stored embeddings, see
[`ann_recall.py`](ann_recall.py) and the [real-vector replay](../docs/adaptive-search.md#real-vectors-separate-bucket-pruning-from-candidate-truncation).
The diagnostic copies a flat checkpoint using a read-only connection and
reports file-level recall, short results, and local latency across independent
probe and candidate budgets.

For public held-out vectors at larger scale, use
[`dynamic_search.py`](dynamic_search.py). The
[real-vector dynamic-search protocol](../docs/performance-dynamic.md) covers
speed/recall trade-offs, cold graph construction, warm policy selection,
actual daemon phases and concurrent file edits.
[`dynamic_compare.py`](dynamic_compare.py) matches separate runs to an
exact denominator and compares p50, p95 and throughput for both phases.
Use `--publication-interval-ms 20` to sample edited SQLite hashes outside
the request path, and `--post-drain-recall-queries 16` to check a settled
snapshot. A separate `--ranked-edits --with-text` control captures file
versions in returned hits.
For a full public corpus with valid training rows,
[`dynamic_mixed_recall.py`](dynamic_mixed_recall.py) computes live recall
bounds against exact Top 10 using mixed rank IDs and publication bounds.

## Before/after

Publish an unchanged baseline and the candidate into separate directories
using the same SDK, architecture and build mode. Keep both together with
their respective published libraries. Record both source revisions.

```sh
python3 benchmarks/run.py \
  --binary baseline=.temp/baseline/publish/mvec \
  --binary candidate=.temp/candidate/publish/mvec \
  --dimensions 1024 --files 1800 --samples 40 --cold-samples 5 \
  --output .temp/mvec-bench.json
```

The first binary is the reference. Every variant gets fresh project roots and
the same committed mvec source and documentation, augmented with deterministic
C# compiler-style source files. Each sample begins immediately before CLI
process creation or an MCP tool call, and ends after the client reads and
parses the response. File edits, watcher synchronization, corpus generation,
and MCP initialization are outside the corresponding search timer. Cold CLI
timings include actual daemon activation. Reopen timings reuse a committed
index and cover both an unchanged working tree and edits while the daemon
was offline. The burst-edit case records the final staged version once after
a series of writes. Query concurrency uses initialized MCP adapters (one per
in-flight request), with consecutive bursts synchronized by a barrier. The
separate pipeline case writes a whole burst to a single MCP pipe before
reading, measures latency from the start of the burst, and matches responses
by their JSON-RPC IDs independently of completion order.

The output includes per-operation durations, p50, nearest-rank p95, counts,
and same-ranked-result checks on paths, offsets and returned text. Compact
mode checks the locations instead. Floating-point similarity scores are not
compared bit-for-bit. `large_exact` explicitly requests exact mode against a
trained ANN index; `large_flat_exact` uses a separate ordinary exact project.
Every variant's fresh index+training is timed before retrieving against a
checkpoint of the baseline's trained database. Each variant reopens its
copy with the identical corpus and embedding space, so lookup comparisons
hold the trained ANN model fixed.
A recall@10 check measures overlap between ANN and exact results on the
synthetic vector fixture. This measures the exercised ANN configuration,
not real model relevance or recall on another vector distribution.

RSS and peak RSS are Linux kernel observations for the serving daemon, not
provider or client memory. SQLite measurements distinguish the live main file,
WAL, and post-shutdown main file; a checkpointed file contains allocation
overhead and capacity for page reuse as well as payloads. Treat small-sample
cold p95 as descriptive; with five samples it is the observed maximum. Use
stable machine load, run paired variants at a shared CPU affinity, and repeat
in reverse order for careful regression investigations.

## Focused experiments

Repeat `--case` to select exact workloads; `--help` lists the choices.
For a delay-bound workload, add a known fixed delay at the HTTP response
boundary. For example, isolate server-side query caching and duplicate
in-flight queries:

```sh
python3 benchmarks/run.py \
  --binary baseline=.temp/baseline/publish/mvec \
  --binary candidate=.temp/candidate/publish/mvec \
  --case warm_mcp_distinct --case warm_mcp_repeat \
  --case warm_mcp_parallel --case cold_query_mcp_parallel \
  --rtt-ms 20 --samples 40 --output .temp/query-delay.json
```

The warm repeat case primes one query before timing; the cold-query burst
starts each wave with a fresh query shared by every adapter. Parallel distinct
queries act as a control. Use `--set LABEL:SECTION.KEY=VALUE` to test an
individual supported tuning knob against the same candidate binary. For
example, compare sequential and concurrent document requests under fixed RTT
by setting `serial:embedding.document_parallelism=1` on one candidate label,
or isolate query/index overlap with `serial:search.overlap_query=false`.

The optional `agent_session` case includes cold MCP startup, cold search, a
single-pipe burst of eight separate questions, two revisits to those same
questions, a burst edit, a search verifying the last version, and a mix of
repeat and new follow-up searches. It records the whole MCP session including
the watcher wait and MCP process exit. Use `--cold-samples` for repeated
sessions at the selected `--rtt-ms`.

The optional churn case repeatedly replaces a wide draft across a stable
two-file corpus. Each search verifies the current draft and the unchanged
sentinel, and the final check ensures a stable live-vector count. To measure
an intentionally low retired-history cap in a short reproducible run:

```sh
python3 benchmarks/run.py \
  --binary baseline=.temp/baseline/publish/mvec \
  --binary candidate=.temp/candidate/publish/mvec \
  --case retired_cache_churn --churn-rounds 48 --churn-sections 48 \
  --set candidate:index.retired_cache_bytes=65536 \
  --output .temp/retired-cache-churn.json
```

Measure default and tuned configurations separately. The tuned example
illustrates stability under long-lived churn; it is not the default cache size.

To capture traces, add `--telemetry ABSOLUTE_DIRECTORY` on a separate run.
The runner clears the telemetry setting by default so result comparisons
represent regular disabled-instrumentation use. See
[telemetry usage](../docs/telemetry.md) for the trace schema.

For isolated SQLite and Vec1 comparisons, use the phase probe with the
published extension of the architecture under test:

```sh
python3 benchmarks/store_phases.py --extension .temp/candidate/publish/vec1.so \
  > .temp/store-phases.json
```

That probe checks ordered search results and stored rows while comparing
SQL query plans and write transaction granularity. Its timings exclude
application, IPC and HTTP overhead.

The cold-index grouping/parallelism probe uses 1,200 one-chunk files and
40 ms of added local provider delay by default:

```sh
python3 benchmarks/index_batches.py .temp/baseline/publish/mvec --batch-size 64
python3 benchmarks/index_batches.py .temp/candidate/publish/mvec --batch-size 64
python3 benchmarks/index_batches.py .temp/candidate/publish/mvec --batch-size 32 --parallelism 1
```

See the [measured comparison](../docs/performance.md) for scenario-specific
results and limits.

## Large local source corpora

Use the real-repository runner to test an immutable local commit rather
than generated compiler-style fixtures. It extracts a Git archive into
temporary project copies, then times the published native binaries on
the same corpus and loopback provider. Only the copies receive indexes
and controlled edits.

```sh
python3 benchmarks/real_repo.py \
  --repo "$HOME/msync" --revision 381aab66426dff4629b7fbc5c717d1cce442d5b7 \
  --binary baseline=.temp/baseline/publish/mvec \
  --binary candidate=.temp/candidate/publish/mvec \
  --binary candidate8=.temp/candidate/publish/mvec --parallelism candidate8=8 \
  --batch-size 128 --dimensions 256 --rtt-ms 40 \
  --stage reopen --stage warm --stage trained --stage edit \
  --output .temp/real-msync-paired.json
```

By default the runner measures just the first search. Add real
`--query` prompts and an `--edit-path` for another repository; this changes
neither the contents of the snapshot nor the provider. The edit test
changes a file in a copy and asserts that search returns its new chunk.
Trained retrieval uses the same checkpoint for all variants.
To test repeated ranked-result hits without rebuilding each index, add
`--share-flat --stage reopen --stage repeat --samples 48` in place of
the four stages above. Each non-reference binary reopens the same flat
checkpoint, and every run primes both cache levels before timing.
See the [measured msync results](../docs/performance-msync.md).

The kernel headers runner uses installed Debian packages as a second
source-bearing corpus. This is a package snapshot, not a full kernel
source checkout. It inventories the selected regular files by content
hash and reports optimized default settings separately from a tuned
batch/concurrency variant:

```sh
python3 benchmarks/kernel_headers.py \
  --baseline .temp/baseline/publish/mvec \
  --candidate .temp/candidate/publish/mvec \
  --source /usr/src/linux-headers-6.12.118+deb13-common \
  --source /usr/src/linux-headers-6.12.118+deb13-amd64 \
  --rtt-ms 20 --samples 12 --output .temp/kernel-headers-real.json
```

The source text in both experiments is real. Vectors are deterministic
test data served locally: the results measure indexing, retrieval,
storage and provider round trips, not the relevance or billing of a
production embedding model.

To compare distinct requests rather than repeated-query cache hits, use
the dense runner. It builds one flat and one trained checkpoint, reopens
copies for each variant, and pipelines eight requests over one MCP
connection. One-request runs provide a control.

```sh
python3 benchmarks/dense_repo.py \
  --repo "$HOME/msync" \
  --binary prior=.temp/prior/publish/mvec \
  --binary candidate=.temp/candidate/publish/mvec \
  --binary mapped=.temp/candidate/publish/mvec --mmap mapped=268435456 \
  --samples 48 --width 8 --rtt-ms 0 --output .temp/msync-dense.json
```

See the [cold indexing and concurrent ranking comparison](../docs/performance-cold-concurrency.md).
Add `--fanout 16 --samples 192` to also send twelve bursts of sixteen
identical exact-text requests, with a different prompt per burst. This
exercises in-flight ranking reuse while retaining the distinct-query controls
and validating the full ordered response against the reference.

### Real incremental and partial updates

`incremental_repo.py` opens identical native SQLite checkpoints built from a
local Git archive. The default cases edit `msync`'s real `Parser.cs`: a
same-width substitution, leading insertion or deletion, rename, and repeated
saves before search. The explicit `futures_prefix` case inserts a short
comment into `LlvmHpirLowerer.Futures.cs`, where the fixed line-oriented
splitter exhibits boundary drift. The timing starts at the CLI or persistent
MCP search call once the watcher has acknowledged the edits. Raw reports
record document/query inputs, daemon `/proc` writes, reuse, and optional
refresh telemetry. The runner checks source completeness and UTF-16
offset/line parity for every published changed-file chunk, plus ordered and
current-text hits for each query. Changed segmentation can change the ranking
digest; compare identical segmentation modes if asserting digest parity.

```sh
python3 benchmarks/incremental_repo.py \
  --binary prior=.temp/prior/publish/mvec \
  --binary candidate=.temp/candidate/publish/mvec \
  --binary stable=.temp/candidate/publish/mvec --stable stable \
  --case futures_prefix --fresh-samples --samples 4 \
  --output .temp/msync-incremental.json
```

By default both frontends run at 0 and 40 ms of fixed added provider delay.
Use `--repeat-query` to prime the same query before edits, which removes fresh
query embedding from the critical path. Use `--fresh-samples` for repeated
same-width shifts: restoring and warming the same checkpoint between samples
prevents earlier edits from prepopulating the shifted suffix in the history
cache. The restore/warmup is outside each search timer. `--batch-size` applies
equally to all variants. On another local Git tree, use `--repo`, `--revision`,
`--path`, and optional repeated `--tree` path selectors to define the corpus.

### Concurrent MCP agents and editor saves

`mixed_repo.py` opens independent copies of one warm checkpoint from the
local MSYNC archive, runs multiple persistent MCP clients, and overwrites
different real source files with fixed-rate, atomic editor save bursts.
Revisions preserve all source except for the generation marker. The runner
checks whole observed versions and nondecreasing generations per client and
path, matches initial and final ordered exact digests across binaries, and
verifies the latest isolated edit with a fresh request. The timed traffic
reports p50/p95/p99, completions per second, provider inputs, and the number
and age of saves missing at query submission. The writer schedule is
independent of how fast the clients complete searches. Each persistent MCP
adapter keeps one request in flight, so throughput describes interactive
agents rather than an externally imposed arrival rate.

```sh
python3 benchmarks/mixed_repo.py \
  --binary prior=.temp/prior/publish/mvec \
  --binary fresh=.temp/candidate/publish/mvec --fresh fresh \
  --binary snapshot=.temp/candidate/publish/mvec --snapshot snapshot \
  --agents 8 --writers 4 --duration 3 --runs 3 \
  --document-rtt-ms 40 --document-rtt-ms 100 \
  --output .temp/msync-mixed.json
```

Use `--novel-every 0` for repeated queries or `--novel-every 1` for entirely
new query texts. `--query-rtt-ms 40` adds a separate floor for cache misses;
the document delay stays unchanged. `--write-interval-ms` sets the per-path
interval between save bursts. For a different local corpus supply `--repo`,
`--revision`, and one project-relative `--edit-file` for each writer. The
local fixture maps source-version probes to the leading chunk of each edited
path and embeds natural queries as ordinary deterministic vectors.
`--telemetry ABSOLUTE_DIRECTORY` provides pass and ranking counts on a
separate traced run. See the [measured results](../docs/performance-mixed.md).
`--auto LABEL` selects adaptive storage for the labeled binary while keeping
the ranking algorithm exact. See the [adaptive storage probe](../docs/performance-storage-auto.md).

Use `--verify-own-saves --agents 8 --writers 8` when each logical agent edits
one file and searches concurrently. Every editor burst also queues a fresh
search for its own file on a second persistent MCP connection. That lane
starts from the acknowledged filesystem save and measures through the first
fresh response, including any backlog in that lane. It checks the source
generation returned against the generation just saved. No status call or
watcher barrier sits between that save and the fresh search. Under
`--snapshot LABEL`, only exploration uses snapshot reads; post-save
verification still uses fresh. Exploration throughput and post-save
verification are reported separately.

```sh
python3 benchmarks/mixed_repo.py \
  --binary baseline=.temp/prior/publish/mvec \
  --binary fresh=.temp/candidate/publish/mvec --fresh fresh \
  --binary hybrid=.temp/candidate/publish/mvec --snapshot hybrid \
  --verify-own-saves --agents 8 --writers 8 --duration 4 \
  --write-interval-ms 500 --document-rtt-ms 100 --novel-every 0 --runs 3 \
  --output .temp/msync-own-save.json
```
