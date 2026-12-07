# Reusing chunks across a local edit

The default `[index] chunking = "line"` cuts each decoded document
using the established line-oriented recipe. An insertion can shift the
next cut to a different line and propagate new chunk hashes through an
unchanged suffix. This is the boundary-shift problem familiar from fixed
slicing; content-defined schemes such as
[FastCDC](https://www.usenix.org/conference/atc16/technical-sessions/presentation/xia)
address it on fresh content, whereas mvec can reuse the previous file
partition already present in its SQLite index.

Opt-in `chunking = "stable"` verifies old chunks code-unit-for-code-unit
at their original offsets from the front and at translated
offsets from the end. The offset translation anchors to the last
non-whitespace code unit so it can also handle omitted whitespace-only
tail chunks. A preserved gap may contain whitespace only. The middle
window is cut with the regular line rules; a narrow nonblank insertion
borrows one neighboring chunk to avoid accumulating tiny chunks on
repeated edits. Unchanged chunks keep their hashes and vectors, while
offsets and line numbers are rebased onto the complete current content.
The existing file-version check still runs before transaction publication.

This mode uses history rather than a canonical partition for every file
version. An already indexed line-mode file of the same target size can
seed it without rewriting a stable snapshot. Fresh content uses the
regular cuts as a seed. Files produced by different edit histories can
have different chunk boundaries, so ranking results across modes do not
have to be identical. Physical text coverage and current source locations
do not depend on edit history. A broad rewrite of the document can still
produce a broad reindex.

## Real-source chunk counts

On MSYNC revision `381aab66426dff4629b7fbc5c717d1cce442d5b7`, at the
normal 1,800 UTF-16 code-unit target, a short leading comment in
`src/Msync.Hir/Hpir/LlvmHpirLowerer.Futures.cs` changed 24 distinct
hashes absent from the old version with canonical cutting, versus 2
with stable cutting (**12× fewer newly required embeddings**). A
120-character leading helper in
`src/Msync.Compiler/Syntax/Parser.cs` changed 27 versus 2
(**13.5× fewer**). These are counts from a source-level probe, not elapsed
wall time or paid-provider usage. Both versions use exact text hashing;
the large gain comes from reusing the matching suffix, not from asking
the provider to approximate a changed vector. The same normal-size probe on
the vendored LLVM `SimplifyCFG.cpp` used 180 versus 2 new hashes
(**90×**) after the short leading comment. The vendored `ValueTracking.cpp`
used 243 versus 2 (**121.5×**) for the leading helper.

The same probe exercised 16,000 deterministic localized changes with
ASCII, supplementary Unicode, CR/LF/CRLF and whitespace-only regions.
It checked exact chunk hashes and complete nonblank source coverage,
proper boundaries, and source offsets and line numbers against the
edited text. Raw measurements are in `.temp/local-chunks/chunk-probe.log`
and `.temp/local-chunks/chunk-probe-vendor.log`.
