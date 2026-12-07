# Local kernel build-tree experiment

The corpus is real source-bearing material already installed in
`/usr/src`: Debian `linux-headers-6.12.118+deb13-common` and its matching
`linux-headers-6.12.118+deb13-amd64` architecture package, both package
version `6.12.118-1`. The selection covers the kernel headers and build
interfaces Debian ships for building external modules; the full Linux
repository has a wider source surface.

`benchmarks/kernel_headers.py` selected nonempty regular source files and
build definitions by extension or Kbuild name, skipped symlinks, and preserved
the selected file bytes and paths under separate package prefixes. It selected
9,726 common files plus 45 architecture files (**9,771 files, 56,112,596
bytes**). The sorted pathname+file-content manifest SHA-256 is
`6d5c254d658dcb8b8423a0b2196ad899204a6dc3c8fa432b2e2e69092fcf5c4e`.
All corpus bytes come from the installed packages. Indexes, configuration,
and edited copies were isolated under the mvec checkout's `.temp/`; package
directories were read-only inputs.

The reference was the Linux x64 Native AOT binary from `14f6dbd`; the
candidate was the previously published performance build `publish-v3`.
The runner and its children were pinned to CPUs 10–13. The benchmark sent
deterministic 256-dimensional vectors over HTTP loopback with **20 ms of added
response delay**, avoiding real provider traffic and credential use. The
timings in this experiment represent the product's transport and retrieval
pipeline, not semantic relevance on kernel source.

```sh
taskset -c 10-13 python3 -B benchmarks/kernel_headers.py \
  --baseline .temp/on-demand.mC0AMY/publish-final/mvec \
  --candidate .temp/perf-final/publish-v3/mvec \
  --source /usr/src/linux-headers-6.12.118+deb13-common \
  --source /usr/src/linux-headers-6.12.118+deb13-amd64 \
  --rtt-ms 20 --samples 12 --output .temp/kernel-headers-real.json
```

The first request includes starting the daemon, indexing the corpus, training
IVF and returning ANN results. Each binary trains its own database for that
single cold timing. Subsequent reopen and warm searches share a checkpointed
copy of the baseline model, so exact and ANN hit parity compare the same
index. With 12 search samples the nearest-rank p95 is the observed maximum.
The edit workload appends one changing comment in an isolated copy of
`include/linux/sched.h`, waits for the watcher, then times a new ANN search.
The optional tuned run increases the candidate's embedding batch capacity
from 32 to 128 and its document concurrency from 4 to 8. This run measures
only the cold indexing scenario.

## Paired results

| Workload | Reference | Candidate, defaults | Ratio |
| --- | ---: | ---: | ---: |
| Cold CLI: index + train + first ANN hit | 91.945 s | 41.128 s | 2.24× |
| Reopen CLI and first ANN hit | 2,318.73 ms | 1,116.84 ms | 2.08× |
| Warm MCP exact on the same trained index, p50 | 4,169.77 ms | 52.66 ms | 79.18× |
| Warm MCP exact, maximum of 12 | 8,357.62 ms | 94.80 ms | 88.16× |
| Warm MCP ANN, p50 | 31.07 ms | 29.26 ms | 1.06× |
| Edit source header then distinct CLI ANN search, p50 | 86.11 ms | 57.95 ms | 1.49× |

Both binaries indexed every selected file, producing 36,894 chunk
references and **36,836 active vectors**. The first cold search submitted
1,442 vs. 1,188 document HTTP requests for identical embedding inputs.
Ordered paths, offsets and returned source-text digests matched for the shared
index reopen, all 12 exact queries, and all 12 ANN queries. The maximum of
12 header-edit searches was 111.40 vs. 113.93 ms; the median win represents
overlapping query and document embedding rather than a reduction in their
input counts (12 document and 12 query inputs in both variants).

Checkpointed fresh databases measured 204,767,232 vs. 205,029,376 bytes.
Native daemon peak RSS was 110,718,976 vs. 112,263,168 bytes during fresh
indexing. These results isolate the principal win: avoiding a slow scalar
scan for exactness on an IVF index while holding the trained data and output
constant. Usual ANN is already near the 20 ms fixture delay, and fresh
indexing includes network, SQLite writes, and IVF training.

The candidate tuned to 128 inputs per batch and eight document workers took
**30.910 s** with **297** document HTTP calls for the same 36,836 inputs.
This is 1.33× faster than the default candidate, or 2.97× faster than the
default reference across both the code and configuration changes. Peak
daemon RSS in the tuned run was 125,952,000 bytes, up from 112,263,168 at
candidate defaults. The cold comparison above holds the defaults fixed.

Raw durations, provider counts, footprints, and comparison hashes are in
`.temp/kernel-headers-real.json`.
