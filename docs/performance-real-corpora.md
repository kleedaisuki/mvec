# Large local source corpora

The [cold indexing and concurrent ranking follow-up](performance-cold-concurrency.md)
measures the next changes on the same MSYNC corpus.

The same native CLI/MCP and SQLite/Vec1 pipeline was tested against real
local source trees. The reference is the on-demand indexing implementation
at `14f6dbd`; the first candidate is the Native AOT build from the preceding
[performance comparison](performance.md). Each pair used the same Linux
x64 host, corpus and deterministic **local** HTTP embedding fixture. No
repository data was sent to an external provider.

- **MSYNC**: Git commit `381aab66426dff4629b7fbc5c717d1cce442d5b7`,
  3,657 archived regular files (44,256,606 bytes), 3,653 indexed files,
  25,688 chunk references and 25,184 live unique vectors. The source checkout
  and its uncommitted changes stayed in place; only archive copies were
  indexed or edited. [MSYNC details and repeat-query replay](performance-msync.md).
- **Debian kernel headers**: 9,771 installed source/build files and
  36,836 live vectors from the common and amd64 packages at 6.12.118.
  This is the distribution's source-bearing package subset, not a full
  Linux Git tree. See the [package manifest and additional results](performance-kernel-headers.md).

## End-to-end results

| Corpus / scenario | Baseline | Candidate | Relative change |
| --- | ---: | ---: | ---: |
| MSYNC: exact on the same trained IVF checkpoint, MCP p50 | 1,875.76 ms | 66.37 ms | **28.26×** |
| MSYNC: ordinary ANN on the same checkpoint, MCP p50 | 49.67 ms | 48.17 ms | 1.03× |
| MSYNC: unchanged reopen, first CLI exact search | 1,196.19 ms | 475.23 ms | **2.52×** |
| MSYNC: real compiler file edit + CLI exact search, p50 | 131.15 ms | 94.04 ms | **1.39×** |
| MSYNC: first CLI exact search, batch 128 in both variants, candidate workers 4 | 38.10 s | 19.92 s | **1.91×** |
| MSYNC: first CLI exact search, batch 128 in both variants, candidate workers 8 | 38.10 s | 17.16 s | **2.22×** |
| MSYNC: first CLI exact search, default batch 32 in both variants | 66.36 s | 28.78 s | **2.31×** |
| Kernel headers: exact on the same trained IVF checkpoint, MCP p50 | 4,169.77 ms | 52.66 ms | **79.18×** |
| Kernel headers: first CLI ANN search including build and training, defaults | 91.95 s | 41.13 s | **2.24×** |

Both corpora use 256-dimensional vectors and the product's 1,800-character
chunk target. The MSYNC fixture adds 40 ms per HTTP response; kernel headers
adds 20 ms. Cold values are individual fresh-build samples; hot retrieval
uses 12 distinct queries per variant. Exact and ANN checks replay the same
baseline-trained checkpoint on each binary; all ordered path/offset/text
digests match. The performance experiment does not score model relevance.
Independently trained cold indexes are not used to assess ANN rank parity.

At batch 128, MSYNC sends 25,184 document inputs in both binaries but uses
311 → 205 HTTP calls. At batch 32 the calls are 895 → 800, again with the
same inputs. The two batch-size experiments used separate paired CPU
affinities; compare within each row. Neither the unchanged reopen nor the
warm queries re-embed documents.

## Repeat-query replay with a committed-index result cache

The repeat path was still doing an exact scan after a query-vector cache
hit. The new bounded ranking cache keys the response by the immutable
query-vector reference, requested mode, top-k limit and projection. It
only reuses results for the same committed index revision. The index
writer brackets ranking-visible commits; while a commit is in progress,
readers use SQLite's normal snapshot and skip the cache. Neither this
cache nor the revision adds a persistent database field.

On the same flat MSYNC checkpoint, each variant replayed 48 persistent MCP
queries after double priming. With 40 ms of added HTTP response delay:

| Variant | p50 | p95 | Query provider inputs |
| --- | ---: | ---: | ---: |
| Original `14f6dbd` | 62.56 ms | 66.82 ms | 48 |
| Prior candidate, vector cache only | 22.90 ms | 27.15 ms | 0 |
| Vector cache + ranked response cache | **2.77 ms** | **3.61 ms** | 0 |

This is **22.58×** vs. the original and **8.26×** vs. the prior candidate
at p50. All three produce the same ordered ranked-content digest. The
new cache retains up to 32 entries and 2 MiB of accounted payload. The
native CLI journey checks telemetry hits and invalidation on committed
edits and deletions using the same query vector.

## Real-file allocation and cold-write ablation

A separate in-process check against the same MSYNC archive read and hashed
all 1,988 indexed C# files (13,107,310 input bytes). Every raw hash and
decoded text matched, as did the chunk hashes, offsets and lines. Eleven
warm trials on one core, .NET 11 with tiered compilation disabled and
alternating implementation order, compared the baseline decode-on-read to
candidate hash-before-decode for the unchanged path:

| Read/hash phase, per sweep median | Baseline | Candidate | Relative change |
| --- | ---: | ---: | ---: |
| Wall time | 353.11 ms | 123.67 ms | **2.86×** |
| Managed allocation | 77,633,600 B | 4,191,672 B | **18.52× less** |

This is phase allocation, not process RSS or whole-application latency.
At zero added HTTP delay on the real MSYNC cold path, SQLite writes took
13.64 s of the 18.72 s median. A further wave-transaction ablation reduced
process-written bytes by 12% while taking 19.58 s. The shipped write path
remains the faster measured variant; see the [isolated write probe](performance-store.md#real-repository-cold-write-ablation).

[Commands and runner definitions](../benchmarks/README.md)
