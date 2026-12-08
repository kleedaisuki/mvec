# Local request telemetry

Set `MVEC_TELEMETRY_DIR` to an absolute path to opt in. Give the CLI or MCP
host and the project daemon the same setting. An on-demand daemon inherits the
environment of its starter; an already running daemon retains its settings until
it exits. For a foreground session:

```sh
export MVEC_TELEMETRY_DIR="$PWD/.mvec/telemetry"
mvec serve
# In another terminal, with the same environment:
mvec search "where is the calling convention applied?"
```

Use a directory outside the indexed files; `.mvec/` is already excluded.
Every writing process has its own `mvec-<pid>-<session>.jsonl` file. No process
shares a write lock with another or needs a collector. New files and directories
created on Unix are owner-only; Windows uses the destination's permissions.
Manage retention where the traces are stored. A sink failure is reported once to
local diagnostics and tracing stops for that process; command output and
behavior stay independent of the sink. With the variable unset, mvec creates
neither records nor files. Trace records contain no queries, document content,
result previews, paths, credentials, or raw provider errors.

## Reading a trace

Records use `schema_version: 1`. Every record gives the process ID, UTC start
time, local elapsed time in microseconds, and an outcome. `phases_us` and
`counts` are sparse maps: absent keys denote work that was not measured or run.
The UTC clock places records on a timeline; local durations use a
[monotonic timer](https://learn.microsoft.com/en-us/dotnet/api/system.diagnostics.stopwatch.getelapsedtime).
Process time before application code starts is measured by an external benchmark.

| Event | Meaning |
| --- | --- |
| `client` | CLI command or MCP tool call through writing its response. Phases: `connect` (includes daemon-launch wait), `ipc_roundtrip`, `render`; reload retries share the request ID. |
| `daemon` | Parsed IPC request through reply write. Search phases: `refresh_wait`, `query_embedding`, `sqlite_search`, `response_write`. `sqlite_queue` is the part of `sqlite_search` spent waiting for a reader lane. `query_origin` distinguishes a provider owner, a shared in-flight request, and a vector cache hit. `search_cache_hit` counts a reused completed ranking, `search_rank_shared` a follower of an in-flight ranking, and `search_rank_executions` a SQLite ranking invocation. `sqlite_shared` measures follower wait. `search_snapshot` identifies reads allowed to open a committed snapshot before the refresh barrier completes. |
| `query_provider` | One query embedding attempt, independently attributed to its originating request even when callers share the result. Sum `query_provider_inputs` to count inputs passed to HTTP; attempts that fail before sending have no input count. |
| `refresh` | One index update, triggered by explicit indexing, search or shutdown. Measures queued time (including any `snapshot_batch` wait), staging, document embedding, file-version verification, SQLite writes, cache trimming and the optional ANN training check. Counts include queued and examined paths, committed file revisions, and document batches/inputs. A single-file delta reports inspected and changed chunk rows plus actual vector activation and pruning counts; set-based splices report `chunk_delta_batches`. |
| `startup`, `shutdown` | Per-daemon lifecycle work. Startup splits configuration, opening SQLite, starting the watcher, and setting up the IPC listener. Shutdown records the final flush and its outcome. |

Successful searches record the effective `search_algorithm`. The
`storage_policy` field identifies the effective wait behavior, including
any automatic fallback after a freshness attempt;
`storage_tier` identifies the resource tier for auto storage, whether
requested directly or set as the workspace default. Compare these separately
from `query_origin` and `search_cache_hit` when attributing an observed speedup.
HNSW records `hnsw_graph` for native traversal and `hnsw_materialize` for
packing candidates and projecting them to files in SQLite. Both are part
of the outer `sqlite_search` phase. `hnsw_ef` records the effort of the graph
execution; compare it with `search_algorithm` if the request fell back.
`hnsw_unavailable` counts fallback before a usable graph result for the opened
revision; `hnsw_fallback_exact` counts fallback after an underfilled graph
result. `ivf_publication` is a separate optional writer job, outside file
refresh timing.
For storage auto, `storage_reader_limit` and `storage_readers_active`
describe the current reader admission, and `storage_mmap_bytes` records the
effective mapping window for the leased SQLite connection.
For automatic freshness, `storage_refresh_budget_us` records the selected
wait allowance (zero means immediate snapshot), `storage_fresh_attempt`
measures actual bounded waiting, and `storage_fresh_deadline_expired`
distinguishes expiration from a predicted immediate snapshot. The oldest
observed outstanding edit age is sampled at admission
(`storage_pending_age_us`) and again when proceeding to a snapshot
(`storage_pending_age_at_snapshot_us`), before SQLite opens the read view.
Detached `algorithm_calibration` records compare file ranking on one
committed view: `recall_files_matched`, `recall_files_expected`,
`recall_files_returned`, and the evaluated HNSW or IVF effort.

Join a `client` to one or more `daemon` records by `request_id`. Join the
daemon triggers and waiters to **one** `refresh` by `refresh_id`, as with
[linked spans](https://opentelemetry.io/docs/specs/otel/trace/data-model/#span-link)
for shared work. Count document inputs from the refresh record, rather than
once per waiting search. Phases can overlap: the client round trip encloses the
daemon request; with `search.overlap_query`, the query embedding can run during
the refresh wait; and the refresh's `document_embedding` is the sum of
individual provider batch durations even when batches run in parallel. Use the
event's `duration_us` for wall time. A shared query provider operation can
finish after a caller returns an indexing error or cancels; count it from its
own record.

```sh
# Client → daemon → shared indexing, using the request IDs from the latest reads:
jq -s 'sort_by(.started_at) |
  map(select(.event == "client" or .event == "daemon" or .event == "refresh") |
      {event, request_id, refresh_id, duration_us, phases_us, counts})' \
  "$MVEC_TELEMETRY_DIR"/mvec-*.jsonl

# Count provider operations independently of how many requests waited.
jq -s '{
  query_inputs: (map(select(.event == "query_provider") | .counts.query_provider_inputs // 0) | add // 0),
  document_inputs: (map(select(.event == "refresh") | .counts.document_inputs // 0) | add // 0)
}' "$MVEC_TELEMETRY_DIR"/mvec-*.jsonl
```
