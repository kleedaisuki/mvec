# Dynamic search: real-vector benchmark

The [adaptive search design](adaptive-search.md) separates resource/freshness
policy from result algorithm. This benchmark holds the vectors, query
embeddings, file-level result policy, invocation transport, and machine
affinity constant while changing the executable and requested policies.
We measure nearest-neighbor recall and retrieval cost, rather than language
model relevance or the latency of a paid provider.

## Data and setup

Use the [official ANN-Benchmarks datasets](https://github.com/erikbern/ann-benchmarks#data-sets):

| Dataset | Supplied training rows | Dimension | SHA-256 |
| --- | ---: | ---: | --- |
| [GloVe-100 angular](https://ann-benchmarks.com/glove-100-angular.hdf5) | 1,183,514 | 100 | `544af1d5e84e112cd4749571dcfd8ca109818a572f850af75a3a09e093a953c4` |
| [NYTimes-256 angular](https://ann-benchmarks.com/nytimes-256-angular.hdf5) | 290,000 | 256 | `6ad5d2cde6d6a6f21528d541901304ebfd40885d6ce6afae37bccbe278254a93` |

Both include 10,000 held-out queries and public point-level Top 100 ground
truth. The NYTimes file contains 239 invalid training rows and 9 invalid query
rows (zero norm or nonfinite); the importer excludes these by the same
nonzero/finite invariant as the serving product. The GloVe file passes that
condition for all rows. This produces 289,761 live NYTimes vectors and
1,183,514 live GloVe vectors. The benchmark uses no network service other than
a local HTTP loopback replay of the held-out vectors.

The [replay driver](../benchmarks/dynamic_search.py) creates tiny deterministic
files and a flat Vec1 checkpoint from public vectors before timing. Each case
opens a copy of that checkpoint with the same files, ranks via the actual
daemon Unix IPC, and checks that no unchanged document got re-embedded. An
explicit exact case also provides per-query file IDs for comparison within
the application, separately from the published ANN-Benchmarks labels.
One public vector maps to one file by default. The separate
`--chunks-per-file` workload groups adjacent public rows under a path and
measures distinct-file ranking; these groupings model projection pressure,
not the semantic structure of source files. A separate [local source-code
diagnostic](adaptive-search.md#real-vectors-separate-bucket-pruning-from-candidate-truncation)
uses existing Voyage Code 4 embeddings from Forge.

## Measurement protocol

- Warm speed: report IPC median/p95/p99 and completions per second, plus
  optional daemon-side phase timing. Retain all measured replies and their
  actual returned algorithms. The default profile sends distinct queries
  and disables query caching, preventing query cache hits from substituting
  for search performance.
- Approximation: report mean and p05 file-level Recall@k against the public
  reference and the application's explicit exact path, and the number of
  responses with fewer than k files. The paired report marks the measured
  Pareto frontier: a point is dominated when another point has at least as
  good a median, throughput, mean recall, p05 recall and result count,
  and improves one of them. Report the 20× median and throughput targets
  independently of recall; explicitly supplied recall floors are reported
  as separate constraints. Record storage policy and tier separately
  from algorithm.
- Build cost and reuse: capture startup time, first search latency and its
  actual mode. Report warmup mode counts and the first observed mode
  transition. An optional bounded readiness warmup keeps submitting requests
  until the measured algorithm produces eight consecutive replies. A
  deadline observation still records the fallback path with its actual mode;
  it does not count as a warmed approximate query. An optional validated
  graph checkpoint carry-over holds the replay endpoint and embedding space
  fixed and reports cold build separately from derivative reopen.
- Update cost: submit a deterministic series of atomic edits concurrently
  with searches, report query tail and completion rates during the same
  write schedule, and run a final fresh drain that verifies each edited
  file's hash in committed SQLite. The standalone query phase is the
  recall comparison, since the edits change the ranking reference.

Example (paths to separately published binaries; `numpy` and `h5py` are
the only additional Python dependencies):

```sh
OPENBLAS_NUM_THREADS=1 taskset -c 6-11 python benchmarks/dynamic_search.py \
  --dataset .temp/dynamic/data/nytimes-256-angular.hdf5 \
  --extension "$baseline/vec1.so" \
  --case "hnsw,$candidate/mvec,hnsw,snapshot" \
  --case "adaptive,$candidate/mvec,auto,auto" \
  --case "old-exact,$baseline/mvec,exact,fresh" \
  --case "old-ivf-tuned,$baseline/mvec,ann,snapshot" \
  --reference old-exact \
  --hint hnsw:hnsw_ef=384 --hint old-ivf-tuned:probe=0.8 \
  --hint old-ivf-tuned:candidates=16 \
  --warmup-until hnsw:hnsw --warmup-until adaptive:hnsw,ann \
  --warmup-limit-seconds 480 --warmup 64 --queries 192 --concurrency 4 \
  --edits 60 --edit-interval-ms 10 --document-delay-ms 10 --telemetry \
  --fixture-cache .temp/dynamic/fixture --reuse-hnsw-checkpoint \
  --provider-port 25541 --output .temp/dynamic/paired-nytimes
```

For a genuinely cold graph omit checkpoint reuse or start with an empty fixture
cache. For a grouping control use `--chunks-per-file 8`; the ground-truth
projection then counts one result per path. Keep the output directory unique
for every run. Compare a phase-timing run to an ordinary run before attributing
short latencies to the ranker rather than telemetry overhead.
For a kernel-only comparison across executable builds, keep the same fixture
and provider port and pass `--graph-origin /path/to/previous/mvec` along with
checkpoint reuse. Inspect the daemon log for actual checkpoint admission.

## Previous-release reference

On Forge (Linux x64, CPUs 0–5, four concurrent callers, 192 different
held-out queries), the previous Native AOT release `d32c69e` produced:

| Dataset | Policy | Warm IPC p50 | p95 | queries/s | Mean public Recall@10 |
| --- | --- | ---: | ---: | ---: | ---: |
| Full NYTimes | exact / fresh | 246.29 ms | 287.24 ms | 15.98 | 98.80% |
| Full NYTimes | default IVF / snapshot | 36.27 ms | 56.08 ms | 102.90 | 72.34% |

The historical exact NYTimes SQLite phase was 242.07 ms at p50, and first
query after process launch was 16.57 s including full file reconciliation.
The historical default IVF first query was 27.67 s including training.
The exact path's 98.80% overlap with the public labels is why paired recall
also uses the exact file IDs returned by mvec itself. The 72.34%-recall
IVF point anchors the old default's accuracy/cost trade-off separately
from the exact or high-recall operating points.

## Paired NYTimes HNSW performance and quality boundary

The persistence-enabled release candidate and previous release replayed the
same set of 192 held-out queries on CPUs 6–11. This experiment is distinct
from the previous-release CPUs 0–5 table above. The first HNSW-configured
request returned exact in 16.42 s; graph activation was first observed
163.20 s into the subsequent warmup. The saved graph was 324 MiB, and the
observed daemon peak resident size was 712 MiB. The auto case reopened this
checkpoint successfully; its calibrated promotion used IVF in this build.

| Case | Warm IPC p50/p95 | queries/s | Mean Recall@10 vs exact | p05 recall vs exact |
| --- | ---: | ---: | ---: | ---: |
| Prior exact / fresh | 290.89 / 404.16 ms | 13.08 | 100% | 100% |
| Prior IVF probe 0.8, overfetch 16 / snapshot | 321.26 / 410.05 ms | 12.26 | 98.80% | 90% |
| Explicit HNSW ef384 / snapshot | 13.34 / 31.36 ms | 243.67 | 91.67% | 60% |
| Auto algorithm / auto storage | 232.65 / 491.40 ms | 14.85 | 94.53% | 70% |

The previous IVF reaches 98.80% mean recall at that tuning, with a median
1.10× longer than its exact path. Its default tuning represents a different
quality point.

HNSW served 192 HNSW replies in the read-only run, with a median SQLite
phase of 8.46 ms. It attained **21.81×** by IPC median and **18.63×**
by throughput, trading 8.33 mean recall points and a p05 of 60% for that
latency. The auto run served 167 IVF and
25 exact replies and stayed in fresh tier 1 throughout its read-only
measurement; raw median gain was **1.25×**. In the mixed HNSW replay, warm
queries p50/p95 were 10.95/32.73 ms, 183 used HNSW, and nine used exact
during revision changes. The final fresh drain checked all 60 committed
edited hashes. There was simultaneous fixture preparation on different
cores, so the first-query cold times include shared-device I/O pressure;
the warmer IPC comparison uses a fixed CPU set.

The same graph's direct native search shows where the missing recall becomes
expensive. A serial diagnostic on CPUs 14–15 used the same 192 held-out query
vectors and native Top 40 candidates (one vector per file here), with no
SQLite projection, remote embedding, or IPC:

| HNSW effort | Mean public Recall@10 | Native median |
| ---: | ---: | ---: |
| 128 | 85.31% | 1.27 ms |
| 384 | 90.78% | 3.57 ms |
| 576 | 91.88% | 5.58 ms |
| 1,024 | 94.32% | 9.15 ms |
| 2,048 | 96.41% | 17.99 ms |
| 4,096 | 97.55% | 33.83 ms |

This is the frontier of one observed M16 graph, not a result for all HNSW
configurations or real embedding spaces. Use
[`dynamic_frontier.py`](../benchmarks/dynamic_frontier.py) with the saved
graph sidecar and the published HNSW library to replay alternative efforts
or compare code generation against identical graph connectivity. A new
graph may also move the quality frontier, so compare construction settings
using the same vectors and holdouts.

A second paired replay on CPUs 10–13 used 192 distinct warmup embeddings
and a separate set of 192 held-out queries. Both candidate efforts used the
same saved topology with the AVX2 kernel.

| Case | Warm IPC p50/p95 | queries/s | Mean/p05 file Recall@10 | Median / QPS speedup |
| --- | ---: | ---: | ---: | ---: |
| Prior exact / fresh | 268.81 / 363.84 ms | 14.17 | 100% / 100% | 1.00× / 1.00× |
| Explicit HNSW ef384 / snapshot | 13.28 / 26.45 ms | 266.71 | 91.72% / 50% | 20.25× / 18.82× |
| Explicit HNSW ef4096 / snapshot | 36.73 / 64.06 ms | 97.34 | 98.59% / 90% | 7.32× / 6.87× |

The daemon phase medians at ef384 were 4.74 ms in the graph and 1.94 ms
in SQLite file materialization; at ef4096 they were 28.98 and 1.34 ms.
Increasing effort buys another 6.87 mean recall points and 40 p05 recall
points on these held-outs, with most of the increased time inside graph
search.

### Native HNSW interventions

On Forge x64, two alternating passes on one NYTimes checkpoint showed that
runtime-dispatched AVX2/FMA reduced the average run median at effort 384 from
2.79 to 2.66 ms, with identical public-label recall. The portable distance
path remains available. The kernel changes neither checkpoint format nor
graph policy.

We separately tested topology and routing on the native side, with 40 raw
candidates projected to ten files and the same 192 held-out queries. Recall
below uses mvec's exact file IDs. Native timings exclude daemon IPC, embedding,
and SQLite path resolution. Both implementations in each pair ran on the same
pinned CPUs on a shared host, where background work can inflate wall-time tails.

| Data and change | Effort | Mean Recall@10 | p05 recall | Native p50 / p95 |
| --- | ---: | ---: | ---: | ---: |
| NYTimes M16, unchanged | 384 | 91.67% | 60% | 3.16 / 4.65 ms |
| NYTimes M32, construction effort 192 | 384 | 95.68% | 80% | 5.55 / 12.14 ms |
| NYTimes M16, unchanged | 1,024 | 95.47% | 70% | 7.65 / 16.81 ms |
| NYTimes M32, construction effort 192 | 1,024 | 98.54% | 90% | 13.69 / 27.10 ms |
| NYTimes M16, greedy upper layers | 2,048 | 97.50% | 90% | 15.09 / 26.36 ms |
| NYTimes M16, upper-layer beam of eight | 2,048 | 97.50% | 90% | 17.64 / 29.45 ms |
| NYTimes M16, full-precision routing | 2,048 | 97.50% | 90% | 18.38 / 34.57 ms |
| NYTimes M16, int8 routing + full-precision rerank | 2,048 | 97.55% | 90% | 16.02 / 27.98 ms |
| Grouped full GloVe M16, full-precision routing | 4,096 | 99.01% | 90% | 20.72 / 33.23 ms |
| Grouped full GloVe M16, int8 routing + full-precision rerank | 4,096 | 98.96% | 90% | 24.34 / 39.78 ms |

NYTimes rows are paired per intervention; the M32, beam and int8 runs are
separate pairs. M32 moves the quality/cost curve and cost 512 s to build
with two workers, increasing the saved graph from 324 to 359 MiB. The upper
beam left p05 unchanged across tested efforts; extra seed discovery failed
to explain the low-recall tail for this graph. The int8 experiment retained
the full-precision graph and reranked a wider candidate set with full scores.
Reranking can improve ordering among reached nodes; recovering a missed node
requires changing traversal. The extra routing mirror alone needs about
75 MB on NYTimes and 123 MB on full GloVe before allocator overhead. Faster
NYTimes routing and slower GloVe routing favor keeping full precision as the
default across embedding spaces. Only AVX2/FMA ships from these native
interventions; explicit HNSW remains an approximate result policy.

### Per-query effort diagnostic

A separate NYTimes run used 672 queries disjoint from the initial 257
warmup and test queries. It split its own query set into 224 training,
224 validation and 224 holdout examples. A scalar rule based on the
distance to the tenth result decided whether to stop at effort 144 or
rerun with effort 1,024; the fixed-effort comparison used the same saved
graph and holdout. The figures below use public labels and native cost,
including the cost of both passes for escalated queries.

| Policy | Mean/p05 Recall@10 | Native p50/p95 | Native mean |
| --- | ---: | ---: | ---: |
| Fixed HNSW ef384 | 90.94% / 60% | 2.65 / 3.95 ms | 2.80 ms |
| Distance-gated ef144 → ef1024 | 92.54% / 70% | 1.19 / 9.94 ms | 2.73 ms |

This gate improved the typical query and recall in that sample while
raising native p95 by 2.52×. The implemented planner compares fixed
operating points; the two-pass gate remains an experimental alternative.

## Early matched GloVe-100 replay (200,000 vectors)

The same persistence-enabled candidate and release `d32c69e` replayed
the first 200,000 valid GloVe-100 training rows against 192 held-out queries
on CPUs 10–13, with four concurrent callers. At this subset size we computed
the geometric reference for the subset, and additionally checked recall
against the release's exact files (both references agreed in this run).

| Case | Warm IPC p50/p95 | queries/s | Mean Recall@10 vs exact | p05 recall vs exact |
| --- | ---: | ---: | ---: | ---: |
| Prior exact / fresh | 70.17 / 111.80 ms | 51.85 | 100% | 100% |
| Explicit HNSW ef512 / snapshot | 9.55 / 18.78 ms | 378.92 | 95.57% | 80% |
| Auto algorithm / auto storage | 15.34 / 65.48 ms | 158.68 | 92.71% | 60% |

The median gains were **7.35×** and **4.57×**. The auto case served 181
HNSW and 11 exact replies, loading the validated graph created by the
explicit case. The explicit point had both higher recall and lower
median latency on this replay; this held-out result shows why a controller
needs distinct paired measurements to estimate costs and recall reliably.
The full 1,183,514-vector experiment groups eight real vectors per path
to control first-reconciliation inode pressure while still testing
file-level deduplication at the full retrieval scale.

## Full GloVe-100, multiple chunks per file

The full-scale run groups all 1,183,514 vectors into 147,940 paths on CPUs
0–5, with the same four-client and 192-query shape and 60 scheduled edits.
The projected public reference and prior exact file IDs agreed over this
held-out set. Each measured response contained ten distinct files.

| Case | Warm IPC p50/p95 | queries/s | Mean Recall@10 vs exact | p05 recall vs exact |
| --- | ---: | ---: | ---: | ---: |
| Prior exact / fresh | 444.84 / 533.80 ms | 8.76 | 100% | 100% |
| Prior IVF probe 0.8, overfetch 16 / snapshot | 452.98 / 536.48 ms | 8.73 | 100% | 100% |
| Earlier explicit HNSW ef576 / snapshot | 27.43 / 57.43 ms | 135.70 | 92.55% | 60% |
| Earlier auto algorithm / auto storage | 218.13 / 280.88 ms | 18.09 | 95.57% | 80% |

The faster HNSW point, the intermediate IVF point chosen by auto, and exact
were on the measured Pareto frontier. Exact dominated the tuned prior IVF
point at this file projection and sample.

At effort 576, every read-only request used HNSW; the median SQLite phase
was 22.74 ms. The raw gains were **16.22×** median and **15.49×** throughput
at 92.55% mean file recall. The auto case used IVF for every read-only reply
and stayed on fresh tier 1, with raw gains of **2.04×** median and **2.06×**
throughput. During the HNSW edit replay, 171 responses used HNSW and 21
used exact; p50/p95 were
10.58/474.39 ms, and the final fresh drain found all 60 new hashes in SQLite.
The query mode fallback matters for tail latency at this scale.

The first request used exact after 11.69 s of cold start and reconciliation.
The graph became queryable 431.18 s into subsequent exact-path warmup and
produced a 619 MiB reusable checkpoint. Peak daemon resident memory in
the read-only phase was 1.27 GiB. The auto case reopened this checkpoint;
the cold construction cost above is reported separately from graph load
and warmed search costs.

The AVX2 candidate reopened the identical saved topology and replayed the
same query set, endpoint, affinity, concurrency, and file grouping. Its
faster operating points are:

| Candidate | Warm IPC p50/p95 | queries/s | Mean/p05 file Recall@10 | Median / QPS speedup vs prior exact |
| --- | ---: | ---: | ---: | ---: |
| Explicit HNSW ef288 / snapshot | 7.09 / 13.50 ms | 491.78 | 88.39% / 50% | 62.76× / 56.14× |
| Explicit HNSW ef384 / snapshot | 7.50 / 12.05 ms | 492.79 | 90.42% / 50% | 59.34× / 56.26× |

Both cases served 192 HNSW replies with ten distinct files each. At effort
288, the measured daemon phase medians were 1.82 ms in the native graph,
1.77 ms in SQLite file materialization, and 3.86 ms in the enclosing search
phase. The 60-edit replay at that point had 171 HNSW and 21 exact replies
with a 9.12/482.95 ms median/p95; the final fresh drain verified all hashes.
These points attain 20× in read-only comparison while exposing their
recall and edit tail costs.

Two versions of the cost/recall controller used the same saved graph and
heldouts with algorithm `auto` and storage fixed at `snapshot`. Both
served 192 HNSW replies with ten distinct files per reply.

| Controller | Chosen effort | Warm IPC p50/p95 | queries/s | Mean/p05 file Recall@10 | Median / QPS speedup vs prior exact |
| --- | ---: | ---: | ---: | ---: | ---: |
| Earlier utility controller | 144 | 10.96 / 19.44 ms | 331.78 | 82.19% / 20% | 40.60× / 37.88× |
| Compact-frontier controller | 288 | 9.22 / 18.75 ms | 365.88 | 88.39% / 50% | 48.24× / 41.77× |

An independent replay with the identical topology reproduced every earlier
ordered file list at effort 144. The later controller reported effort 288
on all 192 measured requests; its ordered file lists exactly matched
the explicit ef288 run. The later controller scouts the compact effort
range before assigning more validation samples. At its first HNSW reply
it had audited ef288 on 24 pairs (217 out of 240 exact files matched)
and ef384 on 15 pairs (140 out of 150 matched).

HNSW promotion was first observed 90.58 s into warmup for the earlier
controller and 70.74 s for the later one. Their first exact requests,
including cold reconciliation, took 9.94 s and 36.10 s respectively.
The later controller served 2,932 HNSW warmup replies before the 192-request
timed phase. It improved median, throughput and both recall summaries
over its predecessor in this replay. The explicit ef384 workload remains a
stronger measured point here. Fixed storage separates these changes from
freshness-tier transitions.

The direct native workload on CPUs 8–9 used the same saved graph, with
distinct-file projection applied to native Top 40 results. The float AVX2/FMA
kernel and previous native library returned the same observed recall.

| HNSW effort | Mean/p05 public file Recall@10 | Prior native p50 | AVX2 native p50 |
| ---: | ---: | ---: | ---: |
| 576 | 92.55% / 60% | 3.67 ms | 3.40 ms |
| 1,024 | 94.95% / 70% | 6.64 ms | 6.08 ms |
| 2,048 | 97.19% / 80% | 13.70 ms | 12.46 ms |
| 4,096 | 99.01% / 90% | 27.79 ms | 26.30 ms |
| 8,192 | 99.79% / 100% | 57.91 ms | 54.66 ms |

This sweep places the high-recall operating point between efforts 2,048
and 4,096 for this graph and workload. The AVX2 improvement is about
1.06–1.10× in this range; graph traversal and file projection remain separate
costs. Direct measurements exclude SQLite, daemon IPC, embedding playback,
queueing, and revision-fallback costs. A 20× median end-to-end gain against
the paired exact reference requires a total below 22.24 ms.
