# Concurrent agent edits and retrieval

Agents exploring a repository and agents verifying their latest edit need
different freshness guarantees. They can share one daemon, one index writer,
and the same exact ranking implementation.

| Search consistency | While a refresh is running | Typical use |
| --- | --- | --- |
| `fresh` (default) | Wait for the pass covering the pending work at admission, or its queued successor | Verify a change, then act on the result |
| `snapshot` | On a warm daemon, request a refresh and rank the currently committed index without waiting for it | Explore code while agents edit elsewhere |

The choice changes which committed data the request may see, not how it
is ranked. A cold daemon completes its initial reconciliation before
serving either mode. Use `mvec search --consistency snapshot "…"`, the
MCP search argument `"consistency":"snapshot"`, or the corresponding
[IPC request field](ipc.md#requests). A project sets its default with
`[search] consistency = "snapshot"`; individual requests can override it
with `fresh`. A snapshot response has the same hit format as an ordinary
search over that committed view.

## Writer and request states

```text
watcher -------------------> pending path set
                                    |
search -> queued pass ------ capture and swap
                                    |
                                    v
                              active pass ------> committed file groups
                                    |
                  restore pending paths on failure;
                      then release queued successor
```

A pass owns the pending path set it captures. Writes observed after capture
remain pending for the next pass. Both eligible paths in a rename notification
enter the pending set together. Searches can share the active pass or one
queued successor, rather than forming a FIFO of repeated reconciliations.
A warm snapshot search can open a short read transaction while the writer
waits for provider replies. A pass requested only by snapshot readers can
collect events until an absolute 12 ms coalescing deadline; later requests
leave that deadline in place. A fresh request or graceful shutdown releases
that timer immediately. The timer targets at most 12 ms of collection; worker
scheduling, provider time and a preceding active pass are separate. Watch events alone
still only record work. Shutdown stops the watcher and expedites the
existing flush under the daemon's shutdown budget.

Each ranking and its hit text come from the same
[SQLite WAL read transaction](https://www.sqlite.org/wal.html#concurrency).
The writer can publish several groups per refresh, so a warm snapshot search
can see a committed prefix of a refresh. It sees every vector in that SQLite
snapshot in exact mode. Snapshot readers can continue using committed data
after a failed refresh. Fresh requests receive the refresh failure; a later
trigger retries queued work. The embedding cache keeps valid successful
provider responses for retry.

Filesystem callbacks arrive asynchronously and can be coalesced or dropped on
overflow. Reconciliation restores the set after overflow or the recovery
interval. The fresh contract is a bounded pass over watcher-observed work,
rather than a filesystem write acknowledgment: a callback can arrive after
capture, and a file changed while its embedding was in flight can be queued
again. Verify against the current source before applying returned offsets to
an actively edited file.

## Cache boundaries

- **Query embedding:** same input and daemon embedding configuration. Same
  in-flight input shares a provider request; a caller can cancel its own wait.
- **Document embedding:** same chunk content. Publication verifies that the
  file still matches the input snapshot. Successful responses can be reused
  even if a more recent edit superseded the file before publication.
- **Ranking:** same committed index revision and effective request shape.
  The key uses the immutable query vector, hit limit, exact-mode flag and
  text inclusion. Matching in-flight requests share one ranking when query
  embedding caching is enabled. Followers can cancel their own wait and leave
  the owner running; they give back any acquired reader slot before awaiting
  it. The number of owners is bounded by the reader pool (up to four). New
  callers recheck the committed revision before joining a flight; the owner
  caches the result only if that revision stayed unchanged. Cache hits avoid
  WAL reads, and the 32-entry LRU is bounded to 2 MiB.

The [local traces](telemetry.md) distinguish a warm detached request
(`search_snapshot`) from a refresh's batching delay (`snapshot_batch`),
and distinguish an actual ranking (`search_rank_executions`), an in-flight
follower (`search_rank_shared`, with `sqlite_shared` wait time), and a cache
hit (`search_cache_hit`). Use the refresh ID to join requests that admitted
or joined the same pass, and count provider inputs from the refresh itself.

This work deduplicates updates by key as in
[Kubernetes client-go's dirty/processing workqueue](https://github.com/kubernetes/client-go/blob/master/util/workqueue/queue.go),
with search and shutdown serving as the triggers here. The choice to wait for
publication belongs to the reader, similar to
[Lucene's generation-aware refresh](https://lucene.apache.org/core/10_3_1/core/org/apache/lucene/search/ControlledRealTimeReopenThread.html).
In-flight ranking reuse follows [singleflight](https://pkg.go.dev/golang.org/x/sync/singleflight):
one result for simultaneous requests with the same key. As in the
[Memcache leases paper](https://www.usenix.org/conference/nsdi13/technical-sessions/presentation/nishtala),
duplicate suppression and protection against publishing an obsolete result
are separate concerns.
The original [session guarantees paper](https://csis.pace.edu/~marchese/CS865/Papers/SessionGuaranteesPDIS.pdf)
distinguishes read-your-writes from selecting a consistent view. That
distinction matters here because the daemon observes filesystem events, not
agent write acknowledgments; neither policy manufactures a write token.

## Real mixed-load measurement

The fixture archives the local MSYNC repository at
`381aab66426dff4629b7fbc5c717d1cce442d5b7` and reopens independent copies of one
committed exact index: 3,653 files, 25,688 chunk references and 25,184 live
256-dimensional vectors. Eight independent MCP adapter processes issue
closed-loop searches with 2 ms think time; four writer workers perform an
independent fixed-rate schedule of three atomic saves per burst (2 ms
between saves) on four real compiler/CLI source files. A separate
loopback HTTP fixture provides deterministic embeddings and controlled
delays for document and query calls, so the results measure scheduling,
storage and transport overhead, rather than external provider costs or
model relevance. The baseline is the prior optimized Native AOT executable,
not the original uncached mvec. Measurements are Linux x64 Native AOT with
four pinned CPUs per run.

The benchmark validates complete saved text and UTF-16 offsets on live source
probes, checks nondecreasing observed versions for each sequential client
and path, compares full ordered hit digests before load and after the final
fresh drain, and checks a deliberate isolated edit after the watcher has
reported it. Exact digests match at equal committed states. During load,
the latency comparison intentionally measures different visibility policies;
a snapshot can answer from a previous commit.

### Warm exploration with regular edits

Each four-second run contains 165 editor saves (300 ms between bursts per
writer) and 100 ms of added document response delay. All queries repeat a
primed working set. Each result below is the median of three paired runs
that rotate the variant order.

| Exact search policy | MCP p50 | MCP p95 | Completions/s | Document inputs |
| --- | ---: | ---: | ---: | ---: |
| Prior optimized binary, fresh | 246.81 ms | 312.90 ms | 34.00 | 58 |
| New binary, fresh | 144.39 ms | 268.57 ms | 52.50 | 59 |
| New binary, snapshot | **13.70 ms** | **46.69 ms** | **349.50** | 54 |

Snapshot yields **18.02× lower p50**, **6.70× lower p95**, and **10.28×
the throughput** of the prior optimized binary. Fresh yields a 1.71× p50
improvement with the unchanged wait-for-refresh policy. All three send a
median of 28 document provider calls in the timed window plus in-flight
search tail. Snapshot sends a median of two additional inputs during final
drain. The main gain is removing the refresh barrier from exploration and
reusing rankings, rather than a reduction in embedding calls.

For version probes, the median run returned an older version than was
already saved at submission on **64.79%** of snapshot probes versus **0%**
in the median runs for both fresh variants. Among the older snapshot
replies, the median run's p95 age of the **first missing save** at submission
was **205.11 ms**. An isolated post-edit snapshot search returned the previous
version in a median of **3.47 ms**; the explicit fresh follow-up saw the new
version in **134.48 ms**. All variants converged to the same committed
results. Use snapshot for exploration and fresh for verification; inspect
live source before using locations in a concurrently edited file.

Daemon median peak RSS was 53.25 MiB (prior), 57.52 MiB (new fresh) and
67.43 MiB (snapshot at 10.28× prior throughput). The database remained
128.60 MiB in all three. Raw measurements are in
`.temp/mixed-results/final-v3-warm-editor-300-repeated.json`.

### Cache and batching controls

- **Ranking fanout:** In a separate traced ABBA control on the same real
  corpus, sixteen pipelined same-prompt requests per burst used
  **75 → 18** flat exact rankings and **1.95 → 0.65 CPU-seconds** across
  the paired runs. Ordered hit digests matched. The trained exact control
  showed the same duplicate suppression. Distinct-prompt controls still
  ran one ranking per request. See
  [dense fanout and distinct controls](performance-dense-read.md#same-prompt-fanout).
- **Snapshot-only 12 ms window:** With all-warm queries, 40 ms document
  delay and three saves per burst, the three-run median p50 went from
  28.81 ms (immediate claim) to 26.66 ms (bounded window); document inputs
  were 103 in both cases. With six saves per burst and a fast 4 ms
  document provider, inputs fell from **143 to 133** across the same
  600-save workload, while median p50 was 32.69 vs 34.33 ms. The timer
  is a small write-amplification tradeoff, rather than the primary search
  acceleration. Fresh or shutdown admission bypasses it.
- **Provider floor:** With a new query every call, 40 ms added query delay
  and 100 ms added document delay at the 120 ms editor cadence, one
  controlled run produced the following p50/p95/throughput:
  prior fresh **287.54/414.96 ms, 27.75/s**; new fresh
  **214.56/258.07 ms, 38.50/s**; snapshot
  **79.67/116.95 ms, 91.25/s**. There was one provider input for every
  timed query. Warm query and ranking reuse account for much of the larger
  result in the repeating-query workload.
- **Sustained supersession:** A separate all-warm run with 120 ms editor
  intervals and 40 ms document delay measured p50 **147.05 → 101.46 →
  27.28 ms** (prior fresh, new fresh, snapshot); p95 age of the first
  missing save on older snapshot replies was **140.83 ms**. Keeping the
  same editor speed and raising the document delay to 100 ms yielded
  **6.76 ms** snapshot p50, while the p95 age of the first missing save
  rose to **3.72 seconds**. Repeated edits can supersede input faster than
  the daemon can verify and publish it. The fast answer in this saturation
  control serves an older commit and measures availability, not freshness.

Run it with [the mixed benchmark entry point](../benchmarks/README.md#concurrent-mcp-agents-and-editor-saves).
Raw local reports for the controls are
`.temp/mixed-rank/paired-trace-v3.json`,
`.temp/mixed-final/window-ablation.json`,
`.temp/mixed-final/window-burst-ablation.json`,
`.temp/mixed-results/final-v3-distinct-query-40.json`, and
`.temp/mixed-results/final-v3-warm.json`.

A separate traced representative run recorded 1,219 daemon search calls
(including priming and verification) on the candidate: 232 rankings,
305 in-flight followers and 682 completed-cache hits. All refresh IDs
referenced by search calls resolved to a local refresh event. See
`.temp/mixed-final/trace-correlation.json` and
`.temp/mixed-final/traces/`.

### Same agents writing and searching

The earlier workload uses separate editors and MCP readers. This control
links all eight logical agents to their own real source file. Each agent
keeps editing on a fixed schedule while an exploration connection searches
and periodically probes that agent's own file. Every three-save burst also
queues one fresh check on the agent's second MCP connection. That lane
measures from the final filesystem save in the burst, through any queued
delay, to the first response. It compares the returned file generation
with the saved generation; a result at or after the saved generation
counts as visible. The check starts directly after save, without polling
the watcher. Verification remains fresh in *every* variant; hybrid
only changes the exploration requests to snapshot reads.

| Workload and mode | Exploration p50/p95 | Exploration completions/s | Save → first fresh reply p50/p95 | First reply at or after own save |
| --- | ---: | ---: | ---: | ---: |
| Warm, prior all fresh | 315.15 / 356.30 ms | 24.50 | 352.08 / 438.34 ms | 192/192 |
| Warm, new all fresh | 208.76 / 243.78 ms | 41.00 | 201.92 / 264.91 ms | 191/192 |
| Warm, new hybrid | **25.58 / 59.86 ms** | **265.25** | 212.05 / 293.67 ms | 180/192 |
| Mixed prompts, prior all fresh | 318.00 / 420.80 ms | 25.88 | 331.45 / 409.39 ms | 178/184 |
| Mixed prompts, new all fresh | 95.27 / 131.81 ms | 80.38 | 108.09 / 145.31 ms | 175/184 |
| Mixed prompts, new hybrid | **38.64 / 101.67 ms** | **156.75** | 122.57 / 175.11 ms | 169/184 |

The warm workload has 192 saves per four-second run, 500 ms between bursts
on each file, and 100 ms of added document delay. The mixed-prompt workload
has 276 saves per run, 350 ms between bursts, and 40 ms of added delay for
document and query embeddings. One in four exploration requests is a new
own-file probe in this second control. Table latencies and rates are
medians across three paired warm runs and two paired mixed-prompt runs;
visibility counts pool all runs. Each workload used eight logical agents
and fixed write and verification counts. Initial and drained exact hit
digests match across variants within each workload.

In the warm control, hybrid exploration is **12.32× faster at p50 and
10.83× higher in throughput** than the prior build, or **8.16× and
6.47×** relative to the same new binary with all-fresh exploration.
The hybrid cost is visible in the verification lane: its first response
takes longer than all-fresh verification, and the first check can miss
the intended version. Fresh waits for watcher-observed work; it does not
carry a version fence for the caller's own write. A completed response
and visibility of the intended version are therefore distinct outcomes.
In warm hybrid exploration itself, 36.0% of own-file probes were behind
the saved generation at submission in the median run, with a stale-probe
p95 first-missing-save age of 195.95 ms.

See [the runner and invocation](../benchmarks/README.md#concurrent-mcp-agents-and-editor-saves).
Raw local reports: `.temp/mixed-own/warm-100.json` and
`.temp/mixed-own/mixed-40.json`.
