# Ignore-aware discovery and indexing

mvec's discovery pass follows the principle of [ripgrep's ignore-aware
walker](https://github.com/BurntSushi/ripgrep/blob/master/crates/ignore/src/dir.rs):
interpret a directory's rules in its lexical scope, check each entry at the
directory boundary, and prune excluded subtrees before visiting them. The file
discovery policy remains distinct from the watcher: the watcher records edits,
renames, and rule changes; the next requested refresh stages eligible content.
Rule edits invalidate discovery even when the changed file itself is outside
the searchable corpus. This mirrors the separation of an event fast path and
recovery scan in [Git's FSMonitor
integration](https://github.blog/engineering/infrastructure/improve-git-monorepo-performance-with-a-file-system-monitor/).
mvec still compares content hashes during a recovery scan, including for
files whose size and timestamp stayed the same.

The walker uses directory-entry metadata and scoped matchers before constructing
paths for accepted entries. Exact names and ordinary suffix globs use ordinal
span comparisons; slash-sensitive patterns use non-backtracking glob matchers,
with a normalized path materialized only for path-anchored rules. Each pass
shares rule scope within the directory tree and runs in the daemon's existing
single-writer refresh pipeline. Legacy projects with the option omitted retain
their existing discovery policy and avoid loading any ignore rules.

## Reproduction

```bash
taskset -c 6-7 python3 benchmarks/discovery.py \
  --baseline .temp/baseline/publish/mvec \
  --candidate .temp/candidate/publish/mvec \
  --output .temp/discovery-perf.json
```

This Linux x64 Native AOT benchmark runs three rotation-ordered repetitions with
a deterministic, local embedding provider at zero added delay. Both scenarios
contain 960 text sources, a query anchor, and a Git ignore file. The
generated-heavy scenario also has 2,880 text artifacts under the pruned
`generated/` subtree. Cold latency goes from an empty index through first CLI
search; reopen latency is the same query after the daemon has exited, with
unchanged source, an existing database, and ordinary OS page-cache reuse.

The script compares the old release with both new-release policies. It
asserts the top exact hit, the expected path counts, `rg --files` parity for
the ignore-enabled scope on these two fixtures, and zero document inputs at
reopen. The repository journey separately checks precedence, anchored and
nested globs, escaped rules, directory moves, incremental events, live
ignore-rule changes, and legacy opt-out.

## Linux x64 results

These are p50s on Forge, comparing Native AOT at `36846ff` with the integrated
release candidate. "Legacy policy" and "Ignore policy" use the same candidate
binary to distinguish filtering cost from all other release changes.

| Corpus (24 files/directory) | Build and policy | Cold first search | Unchanged reopen | Indexed files / document inputs |
| --- | --- | ---: | ---: | ---: |
| Clean | Prior release | 466.5 ms | 104.1 ms | 962 / 962 |
| Clean | Candidate, legacy policy | 528.5 ms | 122.0 ms | 962 / 962 |
| Clean | Candidate, ignore policy | 507.6 ms | 113.2 ms | 961 / 961 |
| Generated-heavy | Prior release | 1723.8 ms | 269.3 ms | 3842 / 3842 |
| Generated-heavy | Candidate, legacy policy | 1485.8 ms | 255.7 ms | 3842 / 3842 |
| Generated-heavy | Candidate, ignore policy | 486.2 ms | 123.6 ms | 961 / 961 |

Pruning the generated subtree reduced cold latency by **3.06×** and changed
unchanged reopen by **2.07×** within the same candidate. The improvement
includes the provider and SQLite work avoided by excluding 2,880 generated
files and the ignore control file. These ratios characterize scope reduction,
not faster embedding or a speedup for every repository. On the clean fixture
the matched ignore policy did not increase either median relative to the
candidate's legacy policy in this run.

The directory-heavy control repeats the same command with `--files-per-dir 1
--artifacts 480`: it intentionally emphasizes rule lookup rather than the
common case of several sibling files sharing one directory. The clean case
adds about 8 ms to candidate reopen with 960 one-file directories, while the
generated case still benefits from pruning.

| Corpus (1 file/directory) | Build and policy | Cold first search | Unchanged reopen | Indexed files / document inputs |
| --- | --- | ---: | ---: | ---: |
| Clean | Prior release | 543.4 ms | 162.6 ms | 962 / 962 |
| Clean | Candidate, legacy policy | 518.1 ms | 162.6 ms | 962 / 962 |
| Clean | Candidate, ignore policy | 555.1 ms | 170.4 ms | 961 / 961 |
| Generated-heavy | Prior release | 723.2 ms | 196.6 ms | 1442 / 1442 |
| Generated-heavy | Candidate, legacy policy | 766.7 ms | 191.8 ms | 1442 / 1442 |
| Generated-heavy | Candidate, ignore policy | 578.3 ms | 182.2 ms | 961 / 961 |

A separate on-host differential check compared exact path sets with
`rg --files` on 19 linked-worktree paths. Both retained the same eight,
including Git common-directory exclusions and precedence across a nested
repository boundary.
