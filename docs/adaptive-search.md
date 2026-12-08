# Adaptive search: cache tiers and independent algorithm selection

The mvec/SQLite/Vec1 pipeline keeps the default `fresh` / `exact` behavior.
An explicitly configured IVF project starts on flat exact, then builds
full-precision IVF after `train_min_vectors` is met. That setting controls
layout preparation; the algorithm planner uses measured query crossover.

The public axes are `consistency = "fresh" | "snapshot" | "auto"` and
`mode = "exact" | "ann" | "hnsw" | "auto"`. The two `auto` values
delegate different choices. Reader settings are hints to storage auto;
index preparation and candidate/probe settings are hints to algorithm
auto. Explicit choices retain their existing contract, and `top_k` is a
result-count request rather than a controller hint. A transport's reported
mode is the algorithm that produced the response.

## Cache policy: Tier 0 / Tier 1

The tier controls residency and reader resources. Either tier supports any
nearest-neighbor algorithm and either wait behavior.

| Tier | Residency and reader behavior |
| --- | --- |
| 0 | Ordinary SQLite pager and OS page cache; release idle adaptive readers. |
| 1 | Keep useful readers warm. Enable a bounded read-side mapping when the observed scan cost and memory budget justify it. |

Within storage `auto`, a separate decision picks the wait behavior for each
request. `fresh` waits for pending indexing; `snapshot` opens the latest
committed view without joining an in-progress refresh. The first
reconciliation is a barrier for all three policies. After startup, `auto`
estimates active and queued refresh costs and gives a likely publication a
short deadline based on recent query arrivals. It sparsely probes overdue
work, and otherwise reads the newest committed SQLite view when the refresh
looks slow or its deadline expires. The same refresh continues to publish;
expiration limits the request's wait, rather than imposing a freshness
guarantee on a stalled provider. Mapping changes the cost of reading a view,
while waiting changes which view is read.

Use the oldest observed unpublished work across active and queued refreshes,
not the wall-clock age of the last commit: a quiet workspace can remain
current indefinitely. Filesystem watcher delivery remains asynchronous.
Explicit request-level `fresh` and `snapshot` always take precedence for
waiting. A workspace in storage auto can keep its resource tier for those
requests; this avoids remapping readers on alternating verification and
exploration. Existing fixed project settings retain their behavior. A committed read
transaction keeps its view regardless of a policy change. Apply changes to
mapping limits or the reader pool only between leases. Cooling releases
runtime resources after hysteresis and a cooldown, without rebuilding the
durable index.

The cache controller observes actual ranking work, refresh wait, and
reader-queue delay separately. Query/result hits and single-flight followers
skip the scan estimator; time waiting for remote embedding contributes to
refresh estimates rather than pager cost. A residency-only transition keeps
cached rankings valid for the same revision and plan.

A read-width trial compares matching execution plans, including HNSW effort
and IVF parameters. A plan transition restarts an unfinished width trial;
a request that took a different ranking fallback contributes to overall
load and queue observations rather than the width or mapping comparison.

## Algorithm policy: select a plan within the requested contract

On either tier, `exact` uses a full-precision exact plan; on a committed IVF
layout it can scan every bucket. `ann` selects the Vec1 IVF path and
`hnsw` selects a graph over the committed live embedding set.
Algorithm `auto` ranks measured operating points by the combined cost of
latency and missed results. Exact is its reference point, rather than a
minimum-recall target for every approximate algorithm.
Choosing `snapshot` does not permit approximation. Mapped reads and
shorter waits likewise have no bearing on the allowed result quality.

HNSW is a derived in-process graph, not a second source of truth. A single
background worker captures the live vectors from a committed SQLite view,
ends the SQL read before graph construction, and applies ordered membership
deltas in short exclusive graph leases. The writer stages each immutable
delta before committing the new revision alongside the SQLite rows. A ranker
pins the graph before opening its WAL view. It copies graph candidates and
the applicable immutable delta under the graph lease, then releases the
lease before scoring or projecting them. If the graph is behind the reader,
the ranker masks affected graph IDs, computes cosine distances for just
their live vectors in memory, and merges both score streams. SQLite still
resolves candidate IDs to files and text inside the same WAL snapshot. A
packed candidate cursor projects a distance prefix including its boundary
ties. The ranker extends the prefix when duplicate chunks leave too few
distinct files. Unchanged vectors retain the chosen HNSW effort. While the
staged delta is small, graph mutation waits for a gap inferred from recent
read arrivals. Larger backlogs drain in short slices. This schedules
derivative maintenance without holding SQLite publication or allowing a
normal edit burst to switch the whole workspace to a full scan.

A cold graph or an uncovered/beyond-budget delta still uses exact ranking
against the same SQLite view. This fallback serves the request without
revoking the calibrated plan or starting a competing quality audit on its
behalf. The persisted rank revision is an additive metadata key; older
binaries ignore it, while checkpoint identity validation still covers edits
made by those binaries.

The graph has a reusable checkpoint under `.mvec/`. The checkpoint pairs a
digest of the graph payload with a digest of the embedding space, live row
IDs, and their vector bytes. This detects drift even if a database has been
modified by an earlier mvec version. Checkpoint publication is atomic per
file; validation falls back to rebuilding if a write was interrupted or
the current database differs. A memory budget limits graph admission, and
the writer can invalidate a bounded backlog rather than retaining unbounded
embedding deltas. Only small graphs get an extra checkpoint refresh on
shutdown to bound the exit cost.

At commit time publish a compact summary of live vectors, dimensions,
footprint, layout and update volume. Begin with
`live_vectors * dimensions * sizeof(float)` as an estimate of bytes to scan;
refine with top-k, actual bucket coverage, the query mix and measured
cost. Read the resulting inputs cheaply at request time rather than
running `COUNT(*)` per request.

- Probe width and raw candidate count are independent. mvec returns files,
  so evaluate recall after grouping by path. The current bounded ANN path
  stops after its first candidate budget; a file-aware refill can widen that
  budget on a short result. If missing neighbors are in unvisited buckets,
  wider candidate collection inside the original buckets cannot recover them.
- Cache and coalescing identity must include the effective algorithm and
  its result-affecting parameters as well as the committed revision,
  requested result count, and output shape.
- A physical layout is worth building only if projected local work saved
  covers training, rebuilding, and incremental maintenance. Budget CPU,
  interactive wall latency, disk/WAL pressure, and memory separately.
- If adding automatic training, copy a bounded consistent sample, end the
  sampling transaction, and train from that sample outside the writer
  transaction. Activation of the new physical layout must still publish
  atomically against the current index, with a matching embedding space
  and compatible layout. Auto activation takes the writer after observed
  document work drains and has its own telemetry event. Clean searches
  continue on the committed view; edits arriving after the atomic rewrite
  starts queue behind it. Measure the rewrite's writer occupancy and WAL
  costs separately from document freshness and centroid computation.
- Calibrate on distinct real query vectors on the same committed view, with
  a deterministic validation split. Compare wall-clock cost after pricing
  observed file-level misses, low-recall tails, and underfill. The default
  trade-off charges a factor of two in effective cost for each additional
  ten percentage points of mean recall loss. Exact wins if the speed gain
  fails to pay the price; a fast useful approximate point can win with
  materially lower recall. Scout the compact graph frontier before
  validating its apparent winner, and give similarly priced candidates
  comparable measurement support. Shadow work has a bounded maintenance budget,
  and expired evidence starts a new cohort. Report effective cache tier,
  freshness, algorithm and search effort separately in telemetry.

The policy follows the cost-based selection and amortization principles in
the [Faiss index guide](https://github.com/facebookresearch/faiss/wiki/Guidelines-to-choose-an-index)
and the workload-dependent overhead explored in
[adaptive indexing research](https://arxiv.org/abs/1203.6405). The effect of
exact mapping and batched scoring on the existing data path is documented
in [exact residency experiments](performance-exact-residency.md).

## Release measurements

Measure the previous installed release and candidate on equal committed
vectors, held-out queries, top-k, response projection, and concurrency.
For approximate search record per-query recall against exact, aggregate
and tail recall, and short results after file grouping. Show the
latency–recall frontier rather than sorting speeds across unlike quality
points. Report p50/p95 latency and throughput separately for warm unique queries, repeated
queries, and overlap with index edits. Report graph/IVF build time,
reopen time and memory as separate costs. Attribute CPU/IO ranking,
reader/refresh waits, transport, and embedding work separately; do not
count bypassing a refresh at a different freshness contract as an
algorithm speedup. Test storage auto without changing the user-selected
algorithm, as well as policy transitions after query-load changes.

## Real vectors: separate bucket pruning from candidate truncation

A read-only backup of the existing Forge mvec index was replayed in RAM.
It held 1,118 live Voyage Code 4 vectors at 1,024 dimensions across 104
files. We sampled one stored chunk vector per file and excluded its source
path from both result sets. The ground truth was the original flat exact
file ranking. A single full-precision 33-bucket model was reused across
the IVF conditions, rotating their measurement order across the same
104 queries. This is a document-neighbor proxy: it isolates retrieval on
real geometry without making new API calls, but it does not substitute for
a labeled natural-language query workload.

| Buckets searched | Candidate chunks | Mean file Recall@10 | Results shorter than 10 | Local p50 |
| ---: | ---: | ---: | ---: | ---: |
| 3 / 33 | 40 (current default at top 10) | 78.4% | 27 / 104 | 0.43 ms |
| 9 / 33 | 40 | 88.9% | 25 / 104 | 0.66 ms |
| 9 / 33 | 160 | 93.7% | 2 / 104 | 0.93 ms |
| 16 / 33 | 160 | 98.0% | 2 / 104 | 1.27 ms |
| 33 / 33 | 40 | 92.8% | 21 / 104 | 1.43 ms |
| 33 / 33 | 1,118 (unbounded control) | 100% | 0 / 104 | 3.64 ms |

Even all buckets at the current candidate cap can underfill after grouping
by file. More probes and more candidates repair different losses. The
independently trained repeat measured 81.3% at 3 buckets / 40 candidates,
98.2% at 16 / 160, and the same 21 short results at all buckets / 40.
The flat p50 was 2.93 and 3.26 ms in the two runs, respectively. The
timings cover the local in-memory Vec1 scan and SQL path grouping, not
embedded-query generation, production disk reads, or concurrent edits.
Full search latency and maintenance costs need separate comparisons when
choosing a production operating point or comparing IVF with HNSW.

```sh
python3 benchmarks/ann_recall.py --database /path/to/flat/index.db \
  --extension /path/to/publish/vec1.so --queries 128
```

## Initial replay on synthetic embeddings

Linux x64, four allowed vCPUs, the published Native AOT executable from
`d32c69e`, and the repository's deterministic loopback provider at zero
added delay. For each size and dimension, full-precision IVF was trained
once for the comparison and the two probe settings replayed the same
checkpoint. Each timing uses 80 warm distinct MCP requests; the exact
control scans every bucket of that checkpoint. The two exact controls
returned identical ordered results in all four cases. File-level recall
is mean top-10 overlap across 20 prompts per cohort.

| Generated files × dimensions | Exact p50 | ANN p50 at 10% / 30% probe | Recall@10 at 10% / 30% |
| --- | ---: | ---: | ---: |
| 512 × 256 | 5.17 ms | 4.33 / 4.65 ms | 34.0 / 56.5% |
| 512 × 1024 | 7.10 ms | 5.04 / 5.27 ms | 28.0 / 56.5% |
| 8192 × 256 | 10.70 ms | 5.05 / 7.09 ms | 38.5 / 57.0% |
| 8192 × 1024 | 26.32 ms | 7.15 / 11.49 ms | 27.5 / 49.5% |

The two sizes generated 711 and 8391 unique document inputs, including
the tracked-text seed shared by the fixture. The timings are client wall
time, not rank CPU cost or index build cost. The hash-derived embeddings
exercise the engine and produce an intentionally artificial neighbor
distribution. These recall numbers do not estimate real code relevance.
They demonstrate that fewer probes can buy speed and lose too many
results in the very same workload, so a table-size threshold is
insufficient as a decision rule.

```sh
exe=$(command -v mvec)
for n in 512 8192; do
  for dim in 256 1024; do
    taskset -c 4-7 python3 benchmarks/run.py \
      --binary p10="$exe" --binary p30="$exe" --set p30:search.probe=0.3 \
      --samples 80 --files "$n" --dimensions "$dim" \
      --case large_exact --case large_ann --output ".temp/adaptive-${n}x${dim}.json"
  done
done
```
