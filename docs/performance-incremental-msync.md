# Incremental updates on real MSYNC source

The corpus is the full Git archive at
`381aab66426dff4629b7fbc5c717d1cce442d5b7` of the local MSYNC project.
Each comparison reopens copies of one full Native AOT flat-index checkpoint:
25,184 live vectors, 256 dimensions, a 1,800-character chunk target and 32 inputs per
document HTTP batch. The single-file comparators are the previous
`.temp/cold-next/final/publish/mvec` executable, the first integrated
`.temp/increment-final/publish/mvec` executable in default `line` mode,
and the same executable with `[index] chunking = "stable"`.
Switching to that mode against the old checkpoint sent zero document inputs
before the timed edits. All timing starts at the CLI or persistent MCP search
boundary after the filesystem watcher reports the change. The controlled
provider listens on loopback; a fixed delay is added per HTTP response, not
per input. Telemetry was enabled equally for all variants.

## Large-file boundary drift

In the 41,127-byte `src/Msync.Hir/Hpir/LlvmHpirLowerer.Futures.cs`, prepend:

```csharp
// TODO(parser): Check when the new syntax can reuse an existing binding.
```

The real line index shifts its chunk boundaries across the file. The stable
mode verifies and reuses the intact suffix, and computes fresh line and
UTF-16 offsets for the current text. Each group consists of four independent
edits restored from the same checkpoint, with location/width preserved and
the TODO tag varied. Restoring is essential: a repeated fixed-width change
otherwise hits cached vectors for the previously shifted suffix and hides
the first-edit cascade.

| Metric | Prior | Candidate line | Candidate stable |
| --- | ---: | ---: | ---: |
| Document inputs for each edit | 24 | 24 | **2** |
| Document source bytes per edit | 41,201 | 41,201 | **1,832** |
| MCP edit + search p50, zero added delay | 52.08 ms | 60.29 ms | **39.78 ms** |
| MCP edit + search p50, 40 ms added delay | 86.08 ms | 90.37 ms | **77.61 ms** |
| CLI edit + search p50, zero added delay | 66.73 ms | 71.61 ms | **56.26 ms** |
| CLI edit + search p50, 40 ms added delay | 106.28 ms | 104.04 ms | **93.83 ms** |
| MCP/40 ms SQLite write phases, median | 15.09 ms | 17.17 ms | **10.24 ms** |
| MCP/40 ms daemon write bytes, median | 405,504 | 417,792 | **155,648** |

This is **12× fewer document inputs** and **22.49× fewer document source
bytes**, with one document request in both modes. Candidate stable shortens
wall time by **1.31×** at zero added delay and **1.11×** at 40 ms for this
MCP query pattern. Distinguish provider work from request delay. The exact
timed query happened to have identical ordered file/offset/text output
throughout; each changed-file index was also independently checked for
complete text coverage, line numbers and UTF-16 offsets. Stable chunking can
produce different rankings because it preserves different chunk boundaries.

## Ordinary parser edits and renames

`src/Msync.Compiler/Syntax/Parser.cs` contains 27 chunks before the edits.
Four samples per client, delay and operation; these variants keep their
history cache between samples (the declared substitutions and header texts
are distinct). With no fixed service delay, MCP same-width substitution
already sends one document input per edit and measured **29.34 → 30.24 ms**
between prior and default candidate. Most ordinary parser prefix insertions
and edit bursts also already send one document input. One stable parser
prefix-insert sample used two inputs instead of one; this is a reason for
keeping the alternate splitter opt-in.

The effects are clearer in cases that cause more work:

- The four CLI/zero-delay parser prefix deletions sent **39 → 4 document
  inputs in total** with stable chunking. One specific deletion used
  **27 → 1**. The different edit widths resynchronized at different
  boundaries, so 27 is a sample, not the typical local deletion.
- A pure rename already required **0** document inputs. The default
  candidate moved the indexed references without a vector activation
  cycle. In the 40 ms/fresh-query MCP group, daemon written bytes fell
  **184,320 → 16,384 (11.25×)**, measured SQLite write time fell
  **7.61 → 2.96 ms**, and full search was **74.56 → 75.47 ms**. All
  ordered hit digests were identical. The ranking/query call still runs
  in this workload and its fixed cost dominates.

## One search after 12 simultaneous same-width edits

The fixture chooses the 12 largest non-generated C# files under the real
source tree, including the parser, several semantic-analysis and lowering
files, and runtime files. There are 256 chunk references across those
files. Each of five samples substitutes one character in each file,
waits until all 12 dirty paths are visible, and then invokes one warmed
MCP query. This measures a multifeature local edit—not an unchanged
ranking-cache hit. There is one document request with 12 inputs and zero
query inputs per search. The result digest is identical in all three
binaries, and each modified file's entire chunk range is verified.

| Metric (zero added provider delay) | Prior | First integrated | Final set-based delta |
| --- | ---: | ---: | ---: |
| MCP edit + search p50 | 50.62 ms | 56.48 ms | 51.31 ms |
| SQLite write phase p50 | 12.69 ms | 20.28 ms | 13.24 ms |
| Daemon written bytes per search, median | 569,344 | 569,344 | 524,288 |
| Daemon write syscalls per search, median | 286 | 285 | 260 |

The final binary `.temp/increment-final/publish-v2/mvec` activates the
set-based delta once per timed update. It reduces application-accounted
write bytes by **7.9%** vs. prior, and keeps end-to-end latency close to
that control. Rankings still cover the whole repository. See
`.temp/increment-bench/paired-multi-v2.json` for the actual source lists,
result digests and phase counts. Replay using
`--case multi_substitute --edit-files 12 --samples 5 --client mcp --rtt-ms 0
--repeat-query`.

Daemon written bytes are Linux `/proc/<pid>/io` accounting during the
timed search (including trace writes when enabled), not physical SSD writes
or SQLite file size. The first- and second-variant runner logs and per-edit
counters are `.temp/increment-bench/paired-futures.json` and
`.temp/increment-bench/paired-parser.json`. See [replay commands](../benchmarks/README.md#real-incremental-and-partial-updates).
