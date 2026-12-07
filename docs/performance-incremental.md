# Incremental updates and local splices

The main comparison uses the full local MSYNC archive at
`381aab66426dff4629b7fbc5c717d1cce442d5b7` and the previous optimized
Native AOT executable (`.temp/cold-next/final/publish/mvec`) as reference.
Paired variants reopen identical committed checkpoints. For the independent
edit series the runner restores that checkpoint before the next sample so
history from the previous edit cannot mask boundary drift. It generates
deterministic 256-dimensional embeddings over loopback HTTP. File writes,
watcher synchronization, checkpoint restores, and query priming are outside
the timed edit-to-search interval.

## Large local edit: full follow-up MCP search

The edited file is the checkout's actual vendored LLVM
`vendor/llvm-reference/llvm/lib/Analysis/ValueTracking.cpp` (428,563 bytes).
Three independent header edits insert a short comment before the existing
text. Each pair uses a 40 ms loopback delay per response, the same provider
batch limit on both variants, and a distinct search query. All variants
index the whole MSYNC archive and the runner validates current source text,
UTF-16 offsets and line numbers. `stable` deliberately preserves historical
chunk boundaries; ranked contents can differ from canonical line chunking
because the input partitions can differ.

| Provider input limit | Prior line chunking p50 | Stable p50 | Doc inputs per edit |
| ---: | ---: | ---: | ---: |
| 32 (project default, initial integrated build) | 209.48 ms | 96.36 ms (**2.17×**) | 243 → 2 |
| 4 (initial integrated build) | 794.92 ms | 102.48 ms (**7.76×**) | 243 → 2 |
| 2 (final integrated build) | 1,436.50 ms | 98.59 ms (**14.57×**) | 243 → 2 |

The **121.5×** provider-input reduction is distinct from the user-visible
latency ratios. With a two-input provider limit, each edit sends **122 → 1**
document requests. The default limit packs the same change into **8 → 1**
document requests. An ordinary edit on an already localized one-input path
still has a fresh provider response on the critical path. For example, the
older and newer stable comparison on the smaller Futures source is governed
by different chunk and request counts; the [real incremental matrix](performance-incremental-msync.md)
records those rows separately.

## What stays local in the index

- **Stable chunks, opt-in.** Verify unchanged prefix/suffix text against the
  prior indexed partition, rebase offsets and line numbers, and rechunk the
  edited window only. Enabling it in a line-mode project with the same chunk
  size keeps already indexed unchanged files. Positions are canonical for
  the current text; partition boundaries on changed files are history-aware.
  The existing raw file version check still reads the file before publishing.
- **Default line-mode row delta.** A fixed-width edit on the actual MSYNC
  Parser file changes one of 27 references. The prior writer performed 27
  deletes plus 27 inserts; the delta writes one chunk row and leaves
  unrelated vector memberships intact. This is **54× fewer chunk-row
  operations**, not a 54× reduction in storage operation latency or disk
  bytes. The ordered splice updates locations whose offsets or lines
  shifted while keeping the same active vector when its text survived.
- **Multi-file row delta.** The set-based writer applies the same idea
  when several existing paths are committed together. In a burst of 12
  fixed-width edits across real compiler files (256 chunk references),
  the delta keeps 244 references and changes 12, rather than deleting
  and reinserting all 256 (**512 → 12** chunk-row operations). Five
  zero-extra-delay MCP samples with a warmed query measured p50
  **50.62 → 51.31 ms** with the same 12 document inputs and ordered
  output. Process write bytes were **569,344 → 524,288**, 7.9% fewer;
  timings include the query and all updates.
- **Rename with a cached vector set.** Publish deletion and replacement in
  the same group when embeddings are already present, and in stable mode
  reuse the old path's layout for matching content. In real Parser renames
  with a fresh query and 40 ms added provider delay, process write bytes
  were **184,320 → 16,384 (11.25×)**, document inputs stayed zero, and
  end-to-end p50 was **74.56 → 75.47 ms**. The query provider request is
  independent of the rename. Both variants return the same ranked hits.

Active vectors, chunk positions and file hashes publish atomically. Exact
search evaluates the full committed vector set in its read snapshot; the
implementation does not turn a local update into an approximate search.
An attempt to switch wide single-file coordinate changes to the bulk writer
was held out after an isolated five-sample LLVM comparison measured
95.18 → 96.56 ms p50. The regular splice remains selected for single files.

## Reproduce

Use the [incremental benchmark commands](../benchmarks/README.md#real-incremental-and-partial-updates).
Raw large-source pairs are in `.temp/increment-final/llvm-batch-32.json`,
`.temp/increment-final/llvm-batch-4.json`, and
`.temp/increment-final/selected-large-batch-2.json`. Additional small-file row
and pipeline measurements are in `.temp/local-delta/parser-edit.json`
and `.temp/increment-bench/paired-parser.json`.
