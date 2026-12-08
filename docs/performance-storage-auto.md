# Adaptive storage: publication delay and reader residency

Storage policy does not select the search algorithm. The storage-isolation
probes request exact search. `fresh` uses the filesystem refresh barrier,
`snapshot` reads the latest commit after startup, and `auto` gives plausible
fresh reads a short deadline based on arrival cadence, estimated refresh
cost and unpublished age. After the deadline, or when publication looks too
slow to attempt, it opens the latest committed view and the same refresh
continues. The age crosses both queued work and the pass in flight.
If an edit supersedes an embedding before publication, the retry carries the
original dirty timestamp: new saves are not evidence that an old edit was
published. Even a fresh pass may return the previous version while a writer
repeatedly invalidates in-flight input; the deadline bounds the request's
intended wait, not the age of the filesystem's newest version.

The read-side tier uses useful local ranking duty and queue pressure, then
compares ordinary pager reads with mapped reads in short trial blocks. Reported
mapping reflects the SQLite-returned window, not a promise of pinned RAM.
Alternative blocks help detect workload changes while the bulk of requests
use the measured winner. Cooling restores ordinary reads and releases idle
managed overflow connections; busy leases are revisited after release.
[SQLite's pragma rules](https://www.sqlite.org/pragma.html#pragma_mmap_size)
require changes outside an active statement. The runtime changes each setting
only after obtaining its reader and before opening the ranking transaction.
Fixed-policy requests retain their configured semaphore. Auto has a separate
bounded admission budget: it measures saturated rank service time, probes a
larger budget only while a queue is sustained, and retains increases only
when the estimated completion rate improves. It discounts CPU capacity
already admitted to fixed readers and backs off after underuse or cooling.
The map trials compare actual SQLite-side work by algorithm pattern. Native
graph traversal is excluded from that comparison, and a fallback through a
different algorithm is not credited to the trial. Neither storage choice
changes the nearest-neighbor algorithm policy.

## Trace of mapping and cooling

An independent loopback fixture used 1,280 generated files, 1,024-dimensional
vectors, and one warm daemon. The driver issued a burst of 160 distinct exact
MCP searches with storage `auto`, waited 6.6 s without ranking, then issued
one more search. The run recorded 8 Tier 0 observations without a mapping,
19 Tier 1 observations without a mapping, and 134 Tier 1 observations with
an 11,448,320-byte mapping. The final request was Tier 0. This verifies
transition and trace behavior, not a claim that mapping speeds up every
workload or that fixture vectors establish semantic relevance.

The IPC admission journey generated 96 files, configured
`reader_parallelism = 1`, and sent 120 exact ranking requests in concurrent
bursts with `auto`. With two logical processors available to the policy, 103
observations used an automatic limit of two and 68 had both lanes admitted;
the 17 fixed-policy observations used exactly one reader throughout. The
journey holds the ranking algorithm and result contract fixed while checking
that a low manual suggestion is advisory for auto and remains binding for
explicit storage. This check is a concurrency observation rather than a
throughput benchmark.

## Mixed workload

Use the [MSYNC replay](../benchmarks/README.md#concurrent-mcp-agents-and-editor-saves)
to compare storage policy with the algorithm held fixed. The driver archives
the real MSYNC source, seeds a common exact checkpoint, then opens independent
copies. Its loopback response delay affects document updates only; there are
no remote provider requests. It separately checks whole saved versions,
monotonic progress per client, one fresh post-edit observation, and full
ranked digests after edits drain. The output reports missing-save age and
fraction so reduced wait never masquerades as identical freshness.

~~~sh
taskset -c 6-9 python3 benchmarks/mixed_repo.py \
  --binary baseline=.temp/baseline/mvec --fresh baseline \
  --binary adaptive=.temp/current/mvec --auto adaptive \
  --binary snapshot=.temp/current/mvec --snapshot snapshot \
  --agents 8 --writers 4 --duration 4 --write-interval-ms 650 \
  --document-rtt-ms 300 --novel-every 0 --runs 2 \
  --output .temp/msync-storage.json
~~~

The `--write-interval-ms 180` variant issues another save before a 300 ms
document response can finish for some files. That overload trial evaluates
retention of dirty age and freshness policy, rather than a steady-state
write-throughput guarantee. `--novel-every 1` replaces repeated prompts with
distinct ones when ranking cost should remain visible.

### Bounded freshness attempts

After the initial reconciliation, automatic freshness has an arrival-based
3–18 ms wait cap. A predicted quick refresh gets a short attempt; an overdue
refresh can get a sparse attempt. When the allowance expires, the request
proceeds on a [committed SQLite WAL view](https://www.sqlite.org/isolation.html)
and the same writer pass continues. The cap applies to freshness waiting,
not ranking, provider work, or an end-to-end response deadline.

A paired managed Release replay used the MSYNC checkpoint below and three
pinned Forge vCPUs. Both executables came from `c09f791` with identical native
Vec1 and the same exact ranking; the candidate added the bounded storage
controller. Both requested storage auto with eight MCP agents, four writers,
300 ms document response delay, and 180 ms between each writer's bursts.
Executable order reversed for the second run.

| Storage auto | p50 latency | p95 latency | Queries/s | Probes missing an already saved version | p95 age of first missing save |
| --- | ---: | ---: | ---: | ---: | ---: |
| Previous controller | 337–693 ms | 850–1,223 ms | 12.0–21.5 | 50.0–68.0% | 2.92–3.33 s |
| Bounded attempt | 18.0–19.5 ms | 50.7–60.7 ms | 232–268 | 96.6–97.1% | 3.65–3.77 s |

Paired p50 and p95 ratios were 17.3–38.5× and 14.0–24.1×; throughput
increased 10.8–22.4×. The daemon traces put refresh-wait p95 at 703–807 ms
before and 7.8–9.2 ms with the deadline. The larger end-to-end tail includes
IPC and MCP response work. Each run issued 270 saves and routed 44–45
document inputs through the local provider. Initial and drained exact
digests matched across both policies. The newest committed view was often
older with the deadline; the table records that trade-off separately.

At a 650 ms save interval in the same paired control, the bounded policy
improved p95 from 551–708 ms to 160–168 ms (3.4–4.2×), and throughput from
36.5–71.0 to 134–136 queries/s (1.9–3.7× paired). Missing-save probes rose
from 66.7–76.3% to 82.6–85.7%; p95 age of the first missing save rose from
0.54–0.71 s to 0.97–0.98 s. Each run issued 78 saves with 24–26 provider
inputs, and initial/drained exact digests matched again. These exact-only
results isolate freshness policy; they do not estimate approximate search
speedup or demonstrate a fixed gain across different write rates.

The following comparisons measured the earlier storage controller against
the previously installed fixed fresh/snapshot paths.

### Publication keeps pace

The MSYNC archive at `381aab66426dff4629b7fbc5c717d1cce442d5b7`
contains 3,653 indexed files and 25,184 live 256-dimensional vectors.
On Forge (Linux x64, four pinned vCPUs), the old Native AOT executable from
`d32c69e` and the candidate answered the same primed prompt set while four
editors made fixed-rate save bursts. Each row gives the ranges of two runs
with the executable order reversed, using 300 ms added document latency and
650 ms between each writer's bursts.

| Exact storage policy | p50 latency | p95 latency | Queries/s | Probes missing an already saved version | p95 age of first missing save |
| --- | ---: | ---: | ---: | ---: | ---: |
| Previously shipped, fresh | 366–372 ms | 654–660 ms | 19.5–21.5 | 0–8.0% | 377 ms in the run with misses |
| Candidate, auto | 6.94–8.75 ms | 32.1–48.0 ms | 327–420 | 67.8–71.3% | 419–448 ms |
| Candidate, snapshot | 8.10–9.26 ms | 39.6–48.8 ms | 423–483 | 73.2–80.6% | 508–572 ms |

Paired p50 improvement for auto versus the previous fresh policy was
42.5–52.7×; paired throughput improvement was 15.2–21.5×. These are
exploration-mode gains when removing a provider refresh barrier is useful.
They do not represent a 20× gain for an equally fresh read, and the table
records the explicit freshness trade-off. Initial and drained ranked
payloads matched.

### Writers repeatedly supersede their input

With the same 300 ms response delay but 180 ms between each writer's
bursts, even a fresh request can miss a previous save: some inputs are
already obsolete when the provider returns. Auto admits fast reads while
the observed edit debt is small, then sends more admissions through the
refresh barrier once debt builds. The split shows up in the tail.

| Exact storage policy | p50 latency | p95 latency | Queries/s | Probes missing an already saved version | p95 age of first missing save |
| --- | ---: | ---: | ---: | ---: | ---: |
| Previously shipped, fresh | 323–346 ms | 644–722 ms | 17.5–19.3 | 66.7–70.8% | 3.52–3.64 s |
| Candidate, auto | 7.10–15.1 ms | 401–638 ms | 58.5–64.3 | 82.9–84.4% | 2.89–3.21 s |
| Candidate, snapshot | 7.41–7.68 ms | 15.5–15.9 ms | 599–620 | 98.7% | 3.76–3.77 s |

Auto preserves a 21.4–48.8× paired p50 gain over the previous fresh policy
here, but throughput increases only 3.0–3.7×. The fixed snapshot benchmark
is faster at the tail and serves materially older versions. The freshness
trade-off remains visible instead of pricing the two policies as equivalent.

## Explicit reader policy replay

The focused Native AOT IPC journey configured `reader_parallelism = 1`.
All 17 observed explicit reads reported one admitted reader; 68 auto reads
ran in Tier 1 with two active readers, and each request returned a complete
exact result.

For a fixed-policy performance check, `benchmarks/real_repo.py` opened the
same warm MSYNC exact checkpoint with two in-turn Native AOT builds, before
and after adaptive reader admission. Both runs pinned one CPU and issued
48 prompts per executable with zero added provider delay. Reversing the
executable order gave matching exact ranked digests and the following
latencies for distinct prompts:

| Replay order | Before p50 / p95 | After p50 / p95 | After/before throughput |
| --- | ---: | ---: | ---: |
| Before, after | 20.56 / 30.12 ms | 20.98 / 33.32 ms | 0.987× |
| After, before | 23.63 / 33.86 ms | 25.32 / 33.25 ms | 0.989× |

The distinct-prompt median rose 2–7% and whole-replay throughput fell about
1%. These builds include other in-turn changes, so the end-to-end result
characterizes the two builds rather than attributing the difference to
the admission path alone.

## Composition check: smaller real-vector index

The published candidate at `c09f791` replayed the first 12,000 NYTimes-256
training rows (11,996 live vectors after the input validity check), 192 held-out
queries, and four concurrent clients on Forge CPUs 12–15. All cases received
the same 64-query warmup ring for at least 28 seconds. The write phase included
60 atomic file replacements at 10 ms intervals and 10 ms of added local
document-provider latency. Dual auto built the graph; auto with fixed snapshot
reopened it. This is a single same-binary replay; the controllers can settle
on different measured plans even against a shared topology.

| Configured algorithm / storage | Query-only p50 / p95 | Mean file Recall@10 vs exact | Mixed p50 / p95 | Mixed queries/s |
| --- | ---: | ---: | ---: | ---: |
| Exact / fresh | 15.92 / 28.23 ms | 100% | 22.37 / 51.32 ms | 161.78 |
| Exact / auto | 10.75 / 21.99 ms | 100% | 14.69 / 27.64 ms | 257.16 |
| Auto / snapshot | 7.44 / 13.47 ms | 96.30% | 15.96 / 36.96 ms | 236.78 |
| Auto / auto | 10.45 / 18.40 ms | 98.59% | 15.82 / 31.75 ms | 241.61 |

Dual auto served 135 HNSW and 57 exact replies in the read-only window, and
69 HNSW and 123 exact replies in the mixed window. All cases verified the
60 updated hashes after the final fresh drain. The query-only recall uses the
same-version exact result; final drain verification measures eventual
publication separately from visibility in individual concurrent replies.
Exact plus storage auto had the best mixed throughput and p95 in this replay.

Reproduce with [`dynamic_search.py`](../benchmarks/dynamic_search.py), four
cases as listed above, `--size 12000 --warmup 64 --warmup-seconds 28
--queries 192 --concurrency 4 --edits 60 --edit-interval-ms 10
--document-delay-ms 10 --telemetry`; use one saved topology across the two
graph-capable cases and `--reference exact-fresh`.

A later native replay using the binary-projection/overlay implementation
compared dual auto to the shipped exact/fresh baseline on those same 11,996
vectors and 60 edits (four clients pinned to Forge CPUs 6–9, 28 seconds of
warmup). Query-only p50/p95 were 8.17/14.09 ms versus 16.28/32.11 ms, and
throughput was 448.84 versus 209.02 queries/s. During writes the respective
medians/tails were 15.10/24.08 versus 25.03/51.00 ms, and throughput was
260.08 versus 155.14 queries/s. The tuned application chose HNSW on all
query-only replies (97.76% mean file recall), and mostly exact under mixed
traffic (165 of 192); the large-corpus multiplier therefore does not
describe this smaller workload.

## Small-file regression check: 104 paths

The published `c09f791` and final deferred-work binaries ran on Forge CPUs
0–5 with 1,143 valid NYTimes-256 vectors grouped into 104 fixture paths.
Each arm started a new daemon from the same flat SQLite checkpoint, so
automatic graph admission was part of the observed behavior. The workload
used 384 distinct held-out queries, four clients, a 64-input warmup ring
for at least eight seconds, and 12 atomic edits at 10 ms intervals with
a 10 ms loopback document-provider delay. A 20 ms publication observer
ran separately. The dual-auto order was before, after, after, before,
with exact/fresh controls before and after the full sequence.

| Actual dual-auto pair | Read-only p50 / p95 | Read-only queries/s | Mixed p50 / p95 | Mixed queries/s |
| --- | ---: | ---: | ---: | ---: |
| Before → after | 6.50 / 12.25 → 5.04 / 8.98 ms | 548.64 → 719.41 | 8.20 / 17.10 → 7.02 / 13.99 ms | 501.63 → 605.18 |
| After → before, expressed before → after | 4.70 / 8.71 → 4.80 / 8.84 ms | 736.93 → 746.40 | 8.25 / 15.97 → 7.60 / 15.21 ms | 511.88 → 560.74 |

The two read-only pairs show different latency directions; both favor the
new binary in read throughput, and both favor it in mixed latency and
throughput. Before selected HNSW on 181 and 377 read-only replies; after
selected HNSW on 328 and 353. Mean file Recall@10 was 99.90–100%, p05 was
100% in every arm, and the number of ordered lists matching explicit exact
was 381–384 of 384. Both builds used mostly exact during edits and verified
all 12 file hashes after draining. First query after listening fell
15.00→10.92 ms and 10.84→9.25 ms; process launch through first reply
varied in both directions (56.53→85.17 ms and 57.46→49.81 ms).

The first exact/fresh bookends suggested a separate mixed-control cost,
so a second, reverse-order repeat used just exact/fresh with a two-second
warmup minimum. All 384 ordered lists matched across these controls:

| Fixed exact/fresh pair, before → after | Read-only queries/s | Mixed p50 / p95 | Mixed queries/s |
| --- | ---: | ---: | ---: |
| After → before | 598.66 → 622.29 | 6.17 / 14.44 → 7.02 / 16.47 ms | 580.68 → 539.48 |
| Before → after | 654.85 → 614.64 | 6.13 / 14.08 → 7.02 / 13.87 ms | 589.34 → 546.18 |

Fixed exact/fresh read throughput varied around parity, while its mixed
median rose about 14–15% and mixed throughput fell about 7% in both
repeats. Mixed SQLite-phase medians moved 2.71→2.78 and 2.53→2.92 ms;
both builds' median refresh waits were about 1 µs. This measures a
small-fixture exact/fresh mixed cost separately from the dual-auto gain,
without identifying a single causal phase.

Reproduce with `dynamic_search.py --size 1144 --chunks-per-file 11
--warmup 64 --queries 384 --concurrency 4 --edits 12 --edit-interval-ms 10
--document-delay-ms 10 --publication-interval-ms 20
--post-drain-recall-queries 16 --telemetry`, the case order and warmup
minima above, and one shared flat fixture cache.
