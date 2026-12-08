# Adaptive storage: publication delay and reader residency

Storage policy does not select the search algorithm. These probes all request
exact search. `fresh` uses the filesystem refresh barrier, `snapshot` reads
the latest commit after startup, and `auto` chooses between those two using
observed arrival cadence, predicted refresh time and the age of currently
unpublished events. The age crosses both queued work and the pass in flight.
If an edit supersedes an embedding before publication, the retry carries the
original dirty timestamp: new saves are not evidence that an old edit was
published. Even a fresh pass may return the previous version while a writer
repeatedly invalidates in-flight input; the bound controls the choice to
bypass the barrier, not a filesystem-visibility guarantee.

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
