# mvec index ownership and data flow

```text
filesystem events -> pending work
                           |
                           v
index, search or graceful exit -> index update -> document embeddings -> SQLite/Vec1
search: index update + query embedding -> committed SQLite/Vec1 hits
```

- The daemon holds the index lock for the lifetime of the process. The watcher
  records project-relative paths, not inferred mutations, and does no embedding
  work. The next update reads the current contents and expands directory events
  to their descendants. Startup, watcher overflow and an elapsed recovery
  interval make a full filesystem reconciliation due at the next update.
  [`FileSystemWatcher`](https://learn.microsoft.com/en-us/dotnet/api/system.io.filesystemwatcher#remarks)
  may report several events for a single operation or drop events on overflow.
- A reconciliation streams the walk instead of collecting a complete path
  list. For ignore-aware projects, one pass owns its cache of directory scopes.
  Directory entries can be pruned while their names are still spans, before
  materializing a path, opening the file, hashing it or requesting an embedding.
  An in-project ignore-rule change invalidates selection and schedules
  reconciliation, including deletion of previously indexed paths now excluded.
- A valid search triggers an index update if work is due. An explicit
  `index` schedules a reconciliation even when the watcher has not observed
  changes; unchanged files retain their embeddings. It waits for the
  reconciliation, with no ranked read or query embedding. The state machine
  permits one running pass and one queued successor. A pass takes the watcher
  paths available when it starts; events delivered afterward remain pending.
  A `fresh` search waits for the assigned pass. After the daemon's
  first successful reconciliation, explicit `snapshot` search returns a
  consistent committed SQLite view while the writer progresses. A pass
  started solely by snapshot search can collect paths for up to 12 ms from
  its original trigger; a fresh search, explicit index request or shutdown
  releases that window.
  Refresh failures preserve committed data and leave work for the next
  trigger. See the [mixed-workload model and measurements](performance-mixed.md).
- Indexing keeps one SQLite writer and overlaps adjacent file groups. The
  document request window refills on individual completions, and the next
  group's HTTP calls start while the current group publishes verified files.
  At most two staged groups are retained. The per-file revision check still
  runs before publication. Large groups derive vector membership from staged
  references and the ordinary chunk index, then apply those changes in the
  same SQLite transaction as the file and chunk updates.
- The query input is independent of the indexed snapshot. Its embedding can
  run in parallel with a document refresh. Ranking begins once the query vector
  is ready and the chosen consistency mode permits it. Similar queries are not interchangeable: the daemon only reuses an
  exact-text vector in the current embedding configuration. Identical
  in-flight requests share one provider operation. The process-local LRU
  retains bounded query and vector bytes; failures are not cached.
- Repeated or shared vectors can also reuse a ranked response for the same
  committed index revision, mode, result limit and projection. Matching
  requests can also share an in-flight ranking without holding another reader
  lease. The response
  cache holds up to 32 entries and 2 MiB of accounted payload. The writer
  uses a [sequence-counter pattern](https://docs.kernel.org/locking/seqlock.html)
  around SQLite commits that affect ranking. During a commit, readers still
  use their normal [WAL snapshots](https://www.sqlite.org/isolation.html);
  they simply skip cache reuse and population. No cache entries persist
  beyond the daemon process.
- CLI and MCP try the existing local endpoint first. On a miss, a separate
  launch lock coalesces concurrent starts without transferring index ownership
  to the client. The client starts the same binary with private stdio and, on
  Unix, a [separate session](https://man7.org/linux/man-pages/man2/setsid.2.html).
  The daemon does not depend on the requesting terminal, a host service
  manager, or the lifetime of an MCP adapter. On Windows, an empty
  [`InheritedHandles`](https://github.com/dotnet/runtime/blob/v11.0.0/src/libraries/System.Diagnostics.Process/src/System/Diagnostics/ProcessStartInfo.cs#L249-L292)
  list limits the child to its redirected stdio and leaves the caller's pipe
  flags unchanged. Unix keeps the default inheritance behavior.
- The project lifecycle CLI uses the local transport and the same two
  locks. Start, stop and restart serialize with client activation on the
  launch lock. The shutdown reply is an acknowledgement, while release of
  the owner lock is the completion barrier. An optional hold suppresses
  future automatic launches until explicit activation. This works without
  the service supervisor or its process IDs; keep foreground mode for
  installations already supervised externally. In that case the supervisor
  still owns restart policy, as described in
  [systemd's service documentation](https://freedesktop.org/software/systemd/man/latest/systemd.service.html)
  and the [USENIX service supervision overview](https://www.usenix.org/system/files/login/articles/login_june_06_jedrzejewski-szmek.pdf).
- An optional [HTTP listener](http.md) dispatches search and status into the
  same project context as local IPC. It shares the index, query cache, reader
  pool, reload guard and idle accounting; it requires no additional daemon.
- A background daemon retires after 900 seconds between requests by default.
  In-flight requests keep it alive; recording watcher events does not.
  A zero idle timeout or a supervised `mvec serve` keeps it running.
  Retirement closes the listener, drains accepted clients, and attempts a
  final update while still holding the index lock, requesting cancellation
  after 10 seconds. Forced termination relies on reconciliation at the next
  daemon's first update. On an observed config edit the old daemon rejects new
  work before dispatch; the client can reconnect without replaying a provider
  call. Pending changes are left for the replacement's first update so they
  are processed with the new file selection and embedding configuration.
- The file hash covers original bytes. Chunk hashes cover the decoded text
  actually sent to the provider. The chunk recipe is part of the per-file
  index identity and does not change the embedding cache's identity. Recheck
  file SHA-256 after the provider round trip. A result for an outdated input
  can populate the content cache, but must not replace the path's index.
- Reconciliation loads the known hashes and chunk recipes in one SQLite
  read. It still hashes the original file bytes, including files whose
  size and modification time stayed the same, but only decodes changed
  documents. Directory enumeration filters basenames before constructing
  full paths. Changed content is staged in bounded groups, submits at most
  `document_parallelism` requests at a time, and rechecks file versions
  before grouped commits. The full decoded file is released after its
  chunks are staged.
- The default partition keeps line-based boundaries. Opt-in stable
  chunking verifies the unchanged portions of the prior layout, rebases
  positions against the new text, and rechunks the edited window. It can
  inherit a same-content layout from a renamed path. The file hash and
  later verification always cover the complete file version.
- Only embeddings referenced by a committed chunk are in the searchable Vec1
  table. The historical content cache is separate so a later rename, copy or
  revert can reuse an embedding. File version, locations, and live vector
  membership change in the same transaction, grouped across staged files.
  Existing references are spliced by position and content rather than
  rewritten for unchanged chunks. An embedding-cached rename publishes
  both paths in the same file group so their live vectors stay in place.
  Inactive embedding payload has its own byte budget. An index pass keeps
  the newest retired versions within that budget; the active index is
  independent. Fresh databases use incremental vacuum to reclaim excess free
  pages. Existing databases reuse freed pages within the existing file.
- The maintenance writer and ranking readers use
  [SQLite WAL](https://www.sqlite.org/wal.html). The query HTTP call is outside
  any transaction; each ranking uses one committed SQL snapshot from candidate
  selection through materializing result text. The default pool leases up to
  four connections, configurable per project, and releases a lease before
  transport serialization. The primary connection also reads status. Overflow
  readers open lazily and use 512 KiB pager targets. Optional per-reader
  mapping (`search.mmap_bytes`) leaves the write path unchanged; mappings
  refer to shared, reclaimable file pages, not separate copies of the vectors
  in the managed heap. A file can change immediately after the final hash
  read (the filesystem and SQLite do not share a transaction); subsequent
  watcher events reconcile it.
- Scoped queries select file paths and rank their chunk references in the
  same WAL snapshot. Literal subtrees are indexed ranges on platforms with
  binary path matching; regular expressions evaluate path metadata without
  scoring unrelated vectors. Vector identity is shared across files, so the
  predicate belongs on paths, ahead of the per-file winner and top-k
  selection. See [scoped ranking measurements](performance-dynamic.md#path-scoped-rank-cost).
- [Vec1](https://sqlite.org/vec1doc.html) supports packed flat exact search
  and trained inverted-file (IVF) search. mvec uses full-precision cosine
  comparison in both modes, with IVF partition pruning for ANN. A search-driven
  update trains the initial model once when configured and large enough, using
  a bounded sample. Exit flushes update the vectors without training a new
  model. Changes to the vectors after training are incremental.
  Exact remains the default. Explicit exact search against a trained index
  visits every IVF bucket through Vec1's packed path, without quantization.
  Equal-score candidates at a native cutoff can belong to any of the tied
  rows. Only selected hits load their preview text; compact clients request
  locations and scores without text. [The Faiss vector search library](https://arxiv.org/abs/2401.08281)
  explains the same IVF recall/work trade-off and the additional loss from
  quantization. We do not quantize by default or add a separate ANN service:
  the Vec1 index and its update transactions share the authoritative database.
- HNSW is a derivative of the active embedding rows, not a second
  authoritative store. A background worker builds it from a SQLite snapshot
  and applies committed membership changes in order. A ranking uses the
  graph only when its revision matches the WAL snapshot; otherwise it can
  fall back to exact against that same database view. The optional graph
  checkpoint is validated against the embedding space and actual live
  vector bytes before reuse. The [adaptive search design](adaptive-search.md)
  separates algorithm selection from read freshness and cache residency.
- The embedding space fingerprint includes provider, endpoint, upstream route,
  document model, dimensions and input formulation. Voyage's
  [document/query roles](https://www.mongodb.com/docs/voyageai/models/text-embeddings/)
  are mapped through OpenRouter's embedding API or sent in Voyage's native
  format. Distinct query models are opt-in for the documented general-purpose
  Voyage 4 space only; code models are not in that family. Embedding spaces are
  never inferred from model names just because dimension counts match.

## Edit-burst measurement

A Linux x64 Native AOT comparison against `9a3c18e` used a loopback embedding
provider and a warm one-file index. Twelve distinct versions of that file
were saved 125 ms apart, followed by a 250 ms quiet period and eight concurrent
searches. The eager index submitted 12 document inputs before search; the
on-demand index submitted zero before search and one in total. Both submitted
eight query inputs and all eight searches returned the final version. This
measures provider input counts for a burst of saves, not provider latency or
the savings when searches are interleaved with every save.
