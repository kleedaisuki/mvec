# Local IPC contract

Given an absolute project directory, connect to:

- Unix (Linux/macOS): `<project>/.mvec/mvec.sock` (Unix domain stream socket).
- Windows: `\\.\pipe\mvec-<hash>` (byte-mode named pipe). Resolve a direct
  symlink/junction on the root if present, trim a trailing directory separator
  unless it is a volume root, uppercase that absolute path using .NET invariant
  casing, encode as UTF-8, and use the lowercase hexadecimal SHA-256 digest.
  The pipe is scoped to the daemon user.

Use a local project root. Keep Unix socket paths below the operating system's
address length limit (104 bytes including the NUL on macOS). Commands without
`--project` discover the nearest parent with `.mvec/config.toml`.

The CLI and MCP adapter activate the background daemon on demand. Clients
that use IPC directly and need a permanently available endpoint can run
`mvec serve` or configure `[daemon].idle_seconds = 0` and run
`mvec daemon start` once. A background endpoint can disappear after idle
retirement or reject a request with `daemon_reloading` before dispatch on a
config edit. `mvec daemon stop --hold` disables automatic activation by
CLI and MCP until an explicit start, restart or foreground launch.

Each connection carries one UTF-8 JSON request terminated by a newline and one
UTF-8 JSON reply terminated by a newline. Open separate connections for concurrent
requests. Requests do not include a project ID; the endpoint selects the project.

## Requests

```json
{"method":"search","query":"Where is native IR lowering implemented?","top_k":10}
{"method":"search","query":"Where is native IR lowering implemented?","mode":"exact"}
{"method":"search","query":"Where is native IR lowering implemented?","consistency":"snapshot"}
{"method":"search","query":"Where is native IR lowering implemented?","mode":"auto","consistency":"auto"}
{"method":"search_scoped","query":"Where is native IR lowering implemented?","paths":["docs","re:^src/.*\\.cs$"]}
{"method":"index"}
{"method":"status"}
```

Successful replies are `{"ok":true,"result":...}`. Unsuccessful replies are
`{"ok":false,"error":{"code":"...","message":"..."}}`. Clients should branch on
`ok` and `error.code`, not parse diagnostic messages.

Scoped IPC clients use `search_scoped` with the optional search parameters
and a nonempty `paths` array. The array selects the union of matching
project-relative literal paths and regular expressions. Using a dedicated
method lets an older daemon reject an unsupported scope rather than return
unrestricted results. HTTP and MCP use their usual search entry points.

Search clients that only need scores and locations can set
`"locations_only":true`. The response uses the same shape with an empty
`chunk` on each hit. Ordinary search keeps the original chunk text.

## Search results

A valid search triggers any due update. With `consistency:"fresh"`,
it waits for the pass that takes the pending watcher paths,
including any reconciliation due at that point. Concurrent searches can
share that pass. A failed refresh returns `indexing_failed` and leaves work
pending for a later trigger.

With `consistency:"snapshot"`, the request waits for the first successful
reconciliation after daemon startup. Thereafter it triggers the same update
but retrieves the latest SQLite view available when ranking starts. An update
can commit several groups, so this may include a prefix of that update's
commits. A detached refresh failure is visible in status and telemetry;
snapshot search can continue reading committed data. Both modes use the same
ranking rules and result schema. A missing consistency uses
`[search].consistency`: `auto` in newly generated configurations and
`fresh` as the fallback for an omitted project setting.
With `consistency:"auto"`, the daemon chooses a wait policy and reader
resource tier using its observed workload. Explicit freshness settings keep
their established semantics. The independent `mode` field accepts `exact`,
`ann`, `hnsw`, or `auto`; omitted values use the project's algorithm
policy. The response reports the effective algorithm, not the word `auto`.
Scoped ranking uses exact similarity over eligible paths before selecting
the requested number of files.

```json
{
  "ok": true,
  "result": {
    "mode": "exact",
    "hits": [
      {
        "path":"src/lower.md",
        "score":0.87,
        "chunk":"The compiler lowers IR here.\n",
        "start_offset":0,
        "end_offset":29,
        "start_line":1,
        "end_line":1
      }
    ]
  }
}
```

Hits are sorted by descending cosine similarity (scores are in [-1, 1]),
one best chunk per file, with root-relative slash-separated paths. `top_k`
uses the project default (10 unless configured) and must be from 1 to 100.
Offsets are zero-based UTF-16 code
units of decoded text (excluding BOM), with an exclusive end. Lines are
one-based and inclusive. Locations refer to the committed snapshot. A file
notification delivered after the update starts can be picked up on a later pass,
even for a write that preceded the search request. ANN may return fewer files
than requested if the probed buckets/candidate limit do not contain enough
distinct paths. An untrained ANN project returns exact hits and reports
`mode:"exact"`; clients may request exact results from a trained index as well.

## Explicit indexing

`index` queues an explicit reconciliation and waits for that pass independently
of the search consistency setting. It shares the single writer and the
existing document embedding cache. It takes no search parameters and reports
index status after the pass commits. A provider or refresh error returns
`indexing_failed`, leaving the failed work eligible for a later update. A
concurrent edit can queue another pass. The command keeps the daemon running
and has no query embedding or ranking stage. This method is local IPC only.

## Status

Status reports `files`, `chunks`, active `vectors`, the on-disk Vec1
layout as `mode` (`exact` or `ann`), and the
native `vec1` build information, `initial_scan_complete`, `busy`,
`pending_paths` and `last_error` when present. `busy` reports a queued or active update;
`pending_paths` counts paths waiting to be processed. An initial or recovery
scan can still be due with zero pending paths. Status leaves index work
pending. Search replies instead report the actual algorithm used for that
request, which can differ from the Vec1 layout.

## Lifecycle control

`mvec daemon status --format json` reports process lifecycle rather than
index state. It opens only an existing daemon endpoint and distinguishes
`running`, `starting`, `stopping` and `stopped`. A successful result can
include the local `pid` and `background` flag. The boolean `auto_start`
reports the project's automatic activation setting. The existing `status`
request and its index status reply are unchanged.

The CLI uses `{"method":"daemon_info"}` and
`{"method":"daemon_stop"}` on the local endpoint. For restart, the CLI
uses `{"method":"daemon_restart"}` to skip the final update under the
previous configuration. Both shutdown methods acknowledge the request; the
CLI then waits for the index lock to become available before reporting
success or launching the replacement. These methods are absent from HTTP
and MCP. Older daemons may return `unknown_method`; stop those once using
their foreground terminal or service manager, then start the upgraded
binary.

## MCP adapter

MCP uses newline-delimited JSON-RPC stdio with the `2025-11-25` initialize
handshake and accepts the earlier wire-compatible revisions. Tool calls forward
to the same local endpoint as the CLI. One MCP connection can run up to eight
tool calls concurrently; clients match responses by their JSON-RPC IDs. Stdin
EOF drains accepted tool calls before the adapter exits.

Presentation is client-side. Interactive CLI search shows locations and
scores by default; redirected CLI output and default MCP tool content retain
their JSON shapes.
`mvec mcp --format compact` returns plain text inside the same MCP content
envelope. Compact search preserves rank order and inclusive source lines, but
omits scores, previews and byte/character offsets. Use JSON for automation
that needs the full result.
