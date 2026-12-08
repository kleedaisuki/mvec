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
  recall comparison, since the edits change the ranking reference. With
  telemetry, summarize joint algorithm, effort, storage policy, resource
  tier and reader limit separately for standalone and mixed replies.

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

### Committed dual-auto comparison

The published build of `c09f791` used algorithm `auto` in both cases.
One case requested storage `auto`; the other fixed storage at
`snapshot`. They ran sequentially in that order on CPUs 0–5, each with
the same copied graph checkpoint, replay endpoint, 64 warmup inputs,
192 held-out inputs and four IPC clients. The warmup ran for at least 90 s;
the approximate-path readiness deadline was 180 s. The edit replay then
issued 60 atomic edits at 10 ms intervals, with a 10 ms document embedding
delay on loopback. The standalone reference uses actual prior exact
file IDs from the identical held-out inputs. The mixed replay records
the algorithm and storage decisions of each search and separately verifies
the 60 committed hashes after a fresh drain. That verification measures
eventual publication; the per-request age of returned contents requires
a different oracle.

| Read-only policy | Actual algorithm and storage | IPC p50/p95 | queries/s | Mean/p05 file Recall@10 | Median / QPS speedup vs prior exact |
| --- | --- | ---: | ---: | ---: | ---: |
| Prior exact / fresh | exact / fresh | 444.84 / 533.80 ms | 8.76 | 100% / 100% | 1.00× / 1.00× |
| Auto algorithm / auto storage | HNSW ef288 / fresh, tier 1 | 8.76 / 16.11 ms | 408.90 | 88.39% / 50% | 50.76× / 46.68× |
| Auto algorithm / fixed snapshot | HNSW ef144 / snapshot | 6.89 / 12.58 ms | 520.39 | 82.19% / 20% | 64.58× / 59.41× |

Each row had 192 queries with ten different file IDs. In dual-auto, the
reader caps were two for 18 queries, three for 110 and four for 64; the
fixed case had four throughout. Dual-auto used a nonzero, approximately
251 MiB mapping window on 37 of the 192 replies. Its tier 1 decision
enables reader and mapping adaptation; individual reads may use a zero
mapping window. Both cases used the same binary and requested automatic
algorithm choice, but selected different efforts. The earlier byte-identical
fixed-snapshot replay selected ef288. These figures compare observed
policy outcomes, including calibration, rather than estimating a
storage-only effect at matched effort.

| Policy during 60 edits | Actual HNSW / exact | Actual snapshot / fresh | IPC p50/p95/p99 | queries/s | Finished within scheduled edit window |
| --- | ---: | ---: | ---: | ---: | ---: |
| Auto algorithm / auto storage | 178 / 14 | 47 / 145 | 9.44 / 705.94 / 2,262.46 ms | 47.31 | 48 / 192 |
| Auto algorithm / fixed snapshot | 192 / 0 | 192 / 0 | 8.79 / 13.98 / 24.26 ms | 429.06 | 192 / 192 |

Dual-auto stayed at tier 1 and used reader caps of three for 73 replies
and four for 119. Its 47 snapshot replies used ef288. The 145 fresh
replies comprised 131 ef288 and 14 exact. The HNSW slices had daemon p95
at most 19.76 ms; the exact/fresh slice had a daemon median of 834.58 ms,
and five of those requests waited between 1.16 and 1.64 s at the refresh
barrier. The fixed-snapshot case used four lanes and ef144 throughout,
so its concurrent replies avoided that barrier. Both cases verified
all 60 edits after the workload and a final fresh drain. That drain
took 450.95 ms after dual-auto and 2,007.44 ms after fixed snapshot;
the drain clocks start after each arm's own work, so these times measure
the remaining wait at that point rather than total publication cost.

### Storage policy at fixed HNSW effort

A second pair used the same committed build, CPU affinity, replay endpoint,
graph, held-out queries and edit schedule. It requested `mode=hnsw`
and `hnsw_ef=288` in both arms, varying only storage consistency:
`auto` followed by `snapshot`. Each arm completed at least 64 warmup
queries and used a 45 s deadline for eight successive HNSW replies.
This keeps the configured algorithm and effort fixed. During real updates,
exact remains the fallback when the graph and SQLite revision cannot be
used together; such fallback is part of the observed policy outcome.

| Read-only storage policy | Actual storage | IPC p50/p95 | queries/s | Median / QPS speedup vs prior exact |
| --- | --- | ---: | ---: | ---: |
| Auto | 192 fresh, tier 1 | 7.87 / 14.37 ms | 460.31 | 56.49× / 52.55× |
| Fixed snapshot | 192 snapshot | 6.96 / 12.85 ms | 496.05 | 63.94× / 56.63× |

Every read-only request used HNSW ef288. The arms returned identical
ordered file lists for all 192 requests, yielding 88.39% mean and 50%
p05 recall against the prior exact file IDs. Auto used reader limits of
two for 14, three for 140 and four for 38 replies; fixed snapshot used
four throughout. This comparison therefore holds the realized algorithm
and output constant for the read-only phase.

| Storage policy during edits | Actual HNSW / exact | Actual snapshot / fresh | IPC p50/p95/p99 | queries/s |
| --- | ---: | ---: | ---: | ---: |
| Auto | 169 / 23 | 25 / 167 | 9.68 / 553.37 / 801.55 ms | 63.29 |
| Fixed snapshot | 172 / 20 | 192 / 0 | 10.25 / 466.10 / 880.37 ms | 71.37 |

Both arms retained a hundreds-of-milliseconds mixed exact tail. In
those exact replies, auto's refresh-wait, SQLite-search and SQLite-lane
queue p95 were 241.69, 709.29 and 279.95 ms, respectively. Fixed
snapshot's corresponding p95s were 0.01, 872.26 and 419.03 ms. Lane
queue time is part of SQLite-search time. Auto's slowest daemon reply
took 918.02 ms, including 241.38 ms at the refresh barrier and
676.52 ms in SQLite. Its refresh ID
`6ad634dbbdfc41ebb98ebe7750d27a09` correlates with the pass that
committed 17 files. The slowest fixed-snapshot reply took 902.57 ms
with 8 µs at the barrier and 901.01 ms in SQLite, of which 419.03 ms
was lane queue. Explicit snapshot removes the per-request refresh
barrier in this replay; revision-compatible graph availability and
queued exact work still determine the tail. Both arms verified all 60
edited hashes after a final fresh drain.

### Dual-auto fallback and maintenance attribution

The follow-up candidate with distinct graph-unavailability telemetry and
IVF publication scheduling replayed the same dual-auto workload against
the committed arm above. It reused the same graph checkpoint and
produced the identical ordered file lists in all 192 read-only requests.
Both arms used HNSW ef288 with fresh admission and tier 1 during that
phase; mean/p05 recall against prior exact was 88.39%/50%.

| Dual-auto build | Read-only IPC p50/p95 | Read-only queries/s | Mixed IPC p50/p95/p99 | Mixed queries/s |
| --- | ---: | ---: | ---: | ---: |
| Committed `c09f791` | 8.76 / 16.11 ms | 408.90 | 9.44 / 705.94 / 2,262.46 ms | 47.31 |
| Attribution follow-up | 8.84 / 17.29 ms | 393.27 | 9.98 / 740.16 / 2,715.73 ms | 43.24 |

During edits, the candidate served 179 HNSW replies and 13 exact;
every exact reply had `hnsw_unavailable=1`, with zero underfill
fallbacks. HNSW ef288 served later requests, including after the last
recorded unavailable admission. Storage selected 151 fresh and 41
snapshot replies, and the reader cap stayed at four. The earlier arm
returned 178 HNSW and 14 exact replies, without the unavailable
reason in its telemetry; it used caps of three or four. Both arms
verified all 60 hashes after a fresh drain.

The candidate's dedicated `ivf_publication` event took 24.85 s and
ended during warmup, before the document edits. The slowest mixed
daemon reply took 3.074 s: 1.987 s at the refresh barrier and
1.087 s in SQLite, including 542 ms of lane queue. Its refresh ID
`6c64fffbe8b943609a51d0505f1efdcd` identifies the 58-file pass,
which waited 1.763 s in the refresh queue. The preceding two-file
pass `3af00aa642334f2c94a92c51b14ce94c` spent 1.747 s in
`index_write`. These measurements distinguish an unavailable graph
from an underfilled search and locate the remaining tail inside the
document refresh and exact read paths. The paired replay demonstrates
clearer attribution; the candidate's measured latency was higher in
this sample.

### Instrumented dual-auto attainment

The primary comparison uses the full grouped GloVe fixture, 192 held-out
requests, four clients, 60 edits at 10 ms intervals, and the 10 ms
loopback document-embedding delay. The exact/fresh denominator,
`c09f791` dual-auto and the integrated overlay/deadline candidate use
the same endpoint and CPU affinity. Both approximate executables start
from the same saved graph. Read-only recall uses the current exact
file IDs. The historical 740 ms-p95 candidate uses this same query
and edit stream with earlier instrumentation, so its figures are
context rather than a second exact denominator.

The publication observer runs a single read-only SQLite connection on
another thread and samples the 60 edited hashes with one indexed lookup
statement per 20 ms period. Each atomic rename has before/after
timestamps on the same monotonic clock as the client request. A missing
hash recorded during a probe gives a lower bound on when publication
can have occurred; a present hash gives an upper bound. These bounds
describe publication backlog at request start and reply, and are separate
from the exact snapshot read by a request and the versions in its hits.
The benchmark runs the 16-query same-revision exact comparison after the
timed phase and fresh drain. Each timed request still performs its
normal IPC; the observer issues its queries on its independent schedule.
Query throughput ends at the last measured reply. The output also
reports the completion interval for **all** replies and **all** edit
publications; dividing the request count by that interval gives a
separate batch rate through publication, rather than a request latency
or throughput measurement.

| Policy/build | Read-only p50/p95 | Read-only queries/s | Mean/p05 file recall | Mixed p50/p95/p99 | Mixed queries/s |
| --- | ---: | ---: | ---: | ---: | ---: |
| Prior exact/fresh | 437.97 / 495.49 ms | 9.05 | 100% / 100% | 510.71 / 793.37 / 885.02 ms | 8.80 |
| `c09f791` dual-auto | 14.94 / 27.19 ms | 240.60 | 90.42% / 50% | 12.51 / 708.85 / 3,009.76 ms | 39.03 |
| Pre-overlay dual-auto, historical | 8.84 / 17.29 ms | 393.27 | 88.39% / 50% | 9.98 / 740.16 / 2,715.73 ms | 43.24 |
| Overlay and deadline dual-auto | 9.66 / 18.43 ms | 376.46 | 88.39% / 50% | 10.45 / 441.36 / 806.41 ms | 74.38 |
| Graph-lease dual-auto | 7.90 / 14.13 ms | 448.29 | 88.39% / 50% | 17.70 / 32.31 / 35.64 ms | 215.99 |
| Binary-pairs dual-auto | 8.66 / 15.30 ms | 411.18 | 92.55% / 60% | 22.36 / 42.41 / 47.16 ms | 181.06 |
| In-memory merged dual-auto | 6.36 / 12.77 ms | 545.85 | 88.39% / 50% | 10.44 / 18.61 / 26.37 ms | 346.48 |
| Deferred graph work / stack scratch dual-auto | 6.02 / 11.40 ms | 588.93 | 82.19% / 20% | 8.17 / 15.67 / 20.15 ms | 435.16 |

The new matched denominators require a read-only p50 at or below 10.95 ms
and a p95 at or below 12.39 ms for 40×. Mixed requires at least
352.10 queries/s and p50/p95 at or below 12.77/19.83 ms. The overlay
candidate reached 45.33× read-only p50 and 41.59× read-only throughput,
with 26.88× at p95. Mixed reached 48.89× p50, 1.80× p95 and 8.45×
throughput. The absolute tail improved over both dual-auto controls,
and this overlay candidate remained below the p95 and mixed-throughput
targets.

The candidate used ef288 for all read-only replies. In mixed traffic,
172 used HNSW and 20 used exact, all with the graph-unavailable counter;
six HNSW replies used an overlay (16 median and 512 maximum changed
IDs), and 16 requests expired their fresh wait budget. Actual storage
was fresh for 107 replies and snapshot for 85. Median rename-to-commit
was bounded at 323–349 ms in the candidate and 2,103–2,125 ms in the
committed run. The faster candidate also completed more replies while
edits were definitely pending: 81 of 192 versus 29 of 192. All 60
hashes were subsequently observed and verified in both runs. The
post-drain recall sample gave 94.38% mean and 70% p05 for the candidate
against exact on the updated snapshot.

A second candidate leased the graph before anchoring the SQLite view
and yielded graph mutation between query leases. This run served
all 192 mixed queries with HNSW ef288, with no uncovered overlay or
exact fallback. Of these, 181 used an overlay (592 median and 880
maximum changed IDs); 47 replies used fresh and 145 used snapshot.
Read-only p50/p95/throughput speedups reached 55.45×/35.06×/49.53×.
Mixed speedups reached 28.85×/24.56×/24.54×. The mixed daemon p95s were
3.06 ms in graph search, 10.17 ms waiting for a graph lease, 11.39 ms in
materialization, 9.52 ms in the SQLite lane queue and 25.10 ms for
the enclosing SQLite phase; these nested timings overlap. Median
rename-to-commit was bounded at 43–72 ms, all 60 edits were observed,
and 142 of 192 replies had at least one definitely pending edit.
Post-drain mean/p05 recall on the same comparison subset was
94.38%/70%.

The binary-pairs diagnostic selected ef576 and returned 192 HNSW replies
under edits. Its mixed materialization p95 remained 11.08 ms, close to
the graph-lease arm's 11.39 ms. Actual effort and reader limits differed
across replays, so their overall timings compare adaptive operating
points. The in-memory merged run selected ef288, scored the live delta
before file projection, and shortened the graph lease. All 192 mixed
replies used HNSW, with 166 overlays (360 median and 656 maximum IDs)
and four reader lanes throughout. Mixed materialization and graph-lease
p95 were 3.05 and 5.86 ms. It reached 68.91× read-only p50, 38.80×
read-only p95 and 60.31× read-only throughput; mixed reached 48.93×
p50, 42.62× p95 and 39.36× throughput. Against the 40× target the
remaining gaps were 12.77 ms measured versus 12.39 ms required for
read-only p95, and 346.48 versus 352.10 mixed queries/s.

The merged run observed all 60 hash publications, with median rename-to-commit
bounded at 38–66 ms and 190 of 192 replies seeing at least one definitely
pending publication at reply time. Three replies used fresh and 189 used
snapshot; there were 19 expired fresh attempts. An offline live-view
oracle checked all 192 mixed file rankings using the saved query windows,
edited-hash observation bounds, and exact old/new vectors. It reproduced
every pre-edit exact reference set before comparing the mixed replies.
Possible/guaranteed exact Top 10 intervals yielded the same 88.39% mean
and 50% p05 recall bound in this replay. The uncertainty calculation
allows edit states that vary within the observation interval, and
performs its vector calculations after the timed requests.

The deferred-work candidate used quiet gaps for bounded graph mutations
and stack scratch buffers for common candidate sizes. This run attained
all six 40× checks on the moderate workload: read-only median/p95/QPS
speedups were 72.72×/43.45×/65.07×, and mixed speedups were
62.52×/50.64×/49.44×. It selected ef144, affirmatively trading recall
for latency against the merged ef288 point. All 192 mixed replies used
HNSW, with 157 overlays (336 median and 640 maximum IDs) and four reader
lanes. The mixed graph-lease p95 was 2.10 ms, compared with 5.86 ms for
merged. Actual storage was snapshot on 188 of 192 mixed replies, with
16 expired fresh attempts. All 60 hash publications were observed
(57–90 ms median rename-to-commit bounds); each mixed reply still had a
definitely pending publication somewhere in the write set. The offline
oracle confirmed the same 82.19% mean / 20% p05 live mixed recall bounds.
The separate 16-query settled check measured 88.13% / 30%.

The last reply arrived at 441 ms, after 44 of 60 renames and at least
35 known publications. All replies and all edit publications completed
within 650–672 ms, equivalent to 286–295 queries/s for that combined
batch (32.45–33.56× the exact arm); the request-only throughput above
measures the faster reply path while updates are still in flight.

A separate same-effort diagnostic used the final executable with
`mode=hnsw,hnsw_ef=288,consistency=auto`, the same moderate workload,
and 64 warmup requests plus graph readiness. Read-only p50/p95
were 6.63/12.15 ms at 537.74 queries/s; mixed p50/p95/p99 were
10.01/17.59/20.36 ms at 378.42 queries/s. All replies used HNSW ef288
and read-only mean/p05 recall was 88.39%/50%, matching the previous
merged operating point. Against the same exact denominator, this
diagnostic reached 66.04×/40.77×/59.41× read-only p50/p95/throughput and
51.00×/45.11×/42.99× mixed. Its live mixed recall bounds also agreed
at 88.39% mean and 50% p05. It demonstrates the higher-recall engine
operating point alongside, rather than in place of, the independently
measured dual-auto choice.

A separate 24,576-vector ranked-edit text control returned editable file
payloads by targeting high-frequency held-out hits. It observed eight
revision-zero and 32 revision-one hits with the committed build, and
four revision-zero and 31 revision-one hits with the overlay build.
The count of version-zero edited hits for queries started after the
new hash was known committed was zero in both replays. This measures
versions in returned hits at this smaller scale, where both automatic
algorithms chose exact; the full-size latency table uses the regular
location-only mix.

### Full-corpus higher edit pressure

A separate full-scale pair kept the same held-out queries and graph,
increased the burst to 96 edits spaced 6 ms apart, and used a 75 ms
loopback document-embedding delay. The exact/fresh denominator was
replayed with that edit schedule and the same observer. It is separate
from the moderate-workload denominator.

| Policy/build | Read-only p50/p95 | Read-only queries/s | Mixed p50/p95/p99 | Mixed queries/s |
| --- | ---: | ---: | ---: | ---: |
| Prior exact/fresh | 414.09 / 463.73 ms | 9.54 | 563.77 / 790.48 / 1,126.74 ms | 8.40 |
| In-memory merged dual-auto | 8.36 / 17.80 ms | 390.92 | 9.78 / 29.04 / 57.36 ms | 317.55 |
| Deferred graph work / stack scratch dual-auto | 5.93 / 11.63 ms | 581.33 | 5.40 / 12.21 / 25.57 ms | 603.31 |

The merged run reached 57.66× mixed p50, 27.22× mixed p95 and
37.80× mixed throughput. All 192 mixed replies used HNSW ef288 with
snapshot admission; 106 included an overlay (256 median and maximum IDs)
and eight had expired fresh attempts. The live-view oracle reproduced
every pre-edit exact set and bounded mixed recall at 88.39% mean and
50% p05. All 96 edit hashes were observed in both arms. Median
rename-to-commit was bounded at 519–544 ms for merged and 689–715 ms
for prior exact. The observer saw at least one definitely pending
publication at every merged reply, versus four replies in the exact
arm. This stress measurement exposes the throughput/publication trade
at a longer provider delay while keeping the observed exact denominator
and quality reference specific to the workload.

The deferred-work arm attained 104.37×/64.75×/71.82× on mixed
p50/p95/throughput. Read-only p50 and throughput reached 69.86×
and 60.92×; read-only p95 was 39.89× against the independent stress
reference. It served all 192 mixed replies with HNSW ef144 and snapshot
admission, with 123 overlays (32 median and 288 maximum IDs). The live
oracle checked all exact anchor sets and gave 82.19% mean / 20% p05
recall in both read-only and mixed. All 96 hashes were observed;
median rename-to-commit was bounded at 452–475 ms. The timed replies
finished by 318 ms, when 53 of the 96 renames had happened and 18
publications were known. The all-replies-plus-publication completion
interval was 1,120–1,142 ms, equivalent to 168–171 queries/s, or
20.01–20.41× the exact arm. That combined batch rate includes the
remaining scheduled writes and their publication, while the 603.31
queries/s rate describes reply completions during the overlapping burst.

## Path-scoped rank cost

A path scope selects file references in the ranking WAL snapshot before
scoring and taking one hit per file. A literal selector supplies two SQLite
primary-key lookups: equality and a BINARY range for its descendants. Literal
selectors share one JSON binding, so a shell-expanded list uses the same
plan as one directory; a 1,536-selector control kept both primary-key
lookups in `EXPLAIN QUERY PLAN` and returned ten hits. Regex predicates and
case-insensitive literal matching test file-path metadata before visiting
matching chunks. Scope ranking reports `exact` and does not train the
unscoped algorithm or mapping-cost models. This uses
[SQLite's indexed range scans](https://sqlite.org/queryplanner.html) for the
common literal scope. A filtered graph traversal such as
[ACORN](https://doi.org/10.1145/3654923) would have to bridge vector nodes to
eligible file references; filtering a fixed global top-k instead would
change the set of candidates available to a selective scope.

On the existing 1,183,514-vector/1,183,514-file GloVe fixture, a single local
SQLite connection opened the flat index read-only with a 256 MiB mmap
window. The location-only top-10 query used the stored vector at embedding
ID 400. Each arm ran once warm, then ten reads per selection with alternating
order. Timings cover ranking SQL and fetching its rows, without embedding,
IPC, concurrent writers, or application result caches.

| Selected files/chunks | Distinct-ID score then join, p50 | One score per matching reference, p50 |
| ---: | ---: | ---: |
| 2,048 (one directory) | 11.36 ms | 11.08 ms |
| 32,768 (16 disjoint directories) | 215.04 ms | 181.55 ms |

Both plans returned identical ordered locations and scores. The reference
plan materializes scoring before the file-window rank, avoiding a distinct
ID pass and join. This corpus has one vector per file; shared embeddings
in real projects are intentionally evaluated at each eligible file reference,
so both files can participate independently. The numbers characterize
literal path scopes, not regex evaluation or global ANN recall.
