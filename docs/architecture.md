# mvec index ownership and data flow

```text
filesystem events -> pending work
                           |
                           v
search or graceful exit -> index update -> document embeddings -> SQLite/Vec1
search: wait for index update -> query embedding -> committed SQLite/Vec1 hits

summary request -> versioned SQLite cache -> Responses API only on miss
```

- The daemon holds the index lock for the lifetime of the process. The watcher
  records project-relative paths, not inferred mutations, and does no embedding
  work. The next update reads the current contents and expands directory events
  to their descendants. Startup, watcher overflow and an elapsed recovery
  interval make a full filesystem reconciliation due at the next update.
  [`FileSystemWatcher`](https://learn.microsoft.com/en-us/dotnet/api/system.io.filesystemwatcher#remarks)
  may report several events for a single operation or drop events on overflow.
- A valid search triggers an index update and waits for it before reading hits.
  A pass takes the paths observed by the watcher at its start, plus a full
  scan when reconciliation is due. A notification from a concurrent write can
  arrive after the pass starts, even if the caller issued the search after the
  write. These paths remain pending for a subsequent pass rather than keeping
  the current pass open. Concurrent searches can share an update. Refresh
  failures preserve committed data and leave work for the next trigger. With
  no pending work or reconciliation, searches only need their query embedding
  and a committed read snapshot. Status and summary requests leave index work
  pending.
- CLI and MCP try the existing local endpoint first. On a miss, a separate
  launch lock coalesces concurrent starts without transferring index ownership
  to the client. The client starts the same binary with private stdio and, on
  Unix, a [separate session](https://man7.org/linux/man-pages/man2/setsid.2.html).
  The daemon does not depend on the requesting terminal, a host service
  manager, or the lifetime of an MCP adapter. On Windows, an empty
  [`InheritedHandles`](https://github.com/dotnet/runtime/blob/v11.0.0/src/libraries/System.Diagnostics.Process/src/System/Diagnostics/ProcessStartInfo.cs#L249-L292)
  list limits the child to its redirected stdio and leaves the caller's pipe
  flags unchanged. Unix keeps the default inheritance behavior.
- A background daemon retires after 900 seconds between requests by default.
  In-flight requests keep it alive; recording watcher events does not.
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
- Only embeddings referenced by a committed chunk are in the searchable Vec1
  table. The historical content cache is separate so a later rename, copy or
  revert can reuse an embedding. File version, locations, and live vector
  membership change in one transaction. Historical caches currently have no
  eviction policy; deletion removes search results, not the cached contents.
- The maintenance writer and a separate long-lived read connection use
  [SQLite WAL](https://www.sqlite.org/wal.html). The query HTTP call is outside
  any transaction; the committed SQL snapshot begins after it returns. The
  dedicated read connection serializes SQLite calls, not remote requests. A
  file can change immediately after the final hash read (the filesystem and
  SQLite do not share a transaction); subsequent watcher events reconcile it.
- [Vec1](https://sqlite.org/vec1doc.html) supports packed flat exact search
  and trained inverted-file (IVF) search. mvec uses full-precision cosine
  comparison in both modes, with IVF partition pruning for ANN. A search-driven
  update trains the initial model once when configured and large enough, using
  a bounded sample. Exit flushes update the vectors without training a new
  model. Changes to the vectors after training are incremental.
  Exact remains the default. [The Faiss vector search library](https://arxiv.org/abs/2401.08281)
  explains the same IVF recall/work trade-off and the additional loss from
  quantization. We do not quantize by default or add a separate ANN service:
  the Vec1 index and its update transactions share the authoritative database.
- The embedding space fingerprint includes provider, endpoint, upstream route,
  document model, dimensions and input formulation. Voyage's
  [document/query roles](https://www.mongodb.com/docs/voyageai/models/text-embeddings/)
  are mapped through OpenRouter's embedding API or sent in Voyage's native
  format. Distinct query models are opt-in for the documented general-purpose
  Voyage 4 space only; code models are not in that family. Embedding spaces are
  never inferred from model names just because dimension counts match.
- Summary cache keys include the summary model/profile and the original SHA-256.
  A path points to the last actual summarized baseline, not the newest version
  observed. This keeps small edits cumulative and makes it possible to return a
  cached summary by hash after a move. The writer uses the regular SQLite
  tables only. It is not invoked by the watcher.

## Edit-burst measurement

A Linux x64 Native AOT comparison against `9a3c18e` used a loopback embedding
provider and a warm one-file index. Twelve distinct versions of that file
were saved 125 ms apart, followed by a 250 ms quiet period and eight concurrent
searches. The eager index submitted 12 document inputs before search; the
on-demand index submitted zero before search and one in total. Both submitted
eight query inputs and all eight searches returned the final version. This
measures provider input counts for a burst of saves, not provider latency or
the savings when searches are interleaved with every save.

## ChatGPT session

The ChatGPT OAuth session is separate from SQLite, the embedding key, and the
summary cache. The browser return goes to a short-lived loopback listener.
[Sign in with ChatGPT registration](https://developers.openai.com/siwc/token-sharing-open-source/sign-in)
uses a per-project stable host ID and issued client ID, PKCE and OIDC signature
validation. Refresh and logout take an exclusive cross-process file lock so a
rotating refresh token cannot be consumed twice. A local atomic replacement
publishes the complete token set after renewal. Only a completed Responses
stream is eligible to write a summary to SQLite. The application's published
binary uses the official endpoints; the test harness injects a local OAuth and
Responses fixture without adding an endpoint override to the CLI or TOML.
