# mvec

mvec is a project-local semantic index daemon. It records file changes as they
happen and updates one shared SQLite/Vec1 index on explicit indexing, search
or graceful shutdown.
CLI, MCP and optional HTTP clients query the same index. Results link to
source lines and can include the complete matching text.

## Quick start

Download the native distribution and checksum manifest from
[GitHub Releases](https://github.com/kleedaisuki/mvec/releases/latest)
for your platform. Keep the Vec1, HNSW and SQLite libraries alongside the
executable. Run `mvec --version` to check the installed build.
On Unix, restore the executable bit if your archive extractor drops it
(`chmod +x mvec`). On Windows use `mvec.exe`.

```sh
cd /path/to/project
mvec init
# Set OPENROUTER_API_KEY in your shell before running index commands.
mvec "Where is native IR lowering implemented?"
mvec daemon status
```

Run commands from the project (or anywhere with `--project DIR`). Search,
index and status requests launch the project's daemon if needed.
New projects default to `mode = "auto"` and `consistency = "auto"`: the
daemon chooses ranking and freshness independently. Use `--consistency fresh`
to wait for pending indexing before retrieving hits. The first update after
startup also reconciles changes made
while the daemon was offline. The watcher records changed paths between
searches; concurrent requests share index work. Identical queries can share
an embedding request and an in-flight ranking, or reuse their cached results
for the current committed index revision. Status leaves index work pending.

For multiple agents exploring while others edit, use
`mvec search "where is the parser?" --consistency snapshot` or pass
`"consistency":"snapshot"` to `mvec_search`. Once initialized, the daemon
starts any due refresh and searches a complete committed SQLite view without
waiting for document embeddings. Results can refer to an earlier saved
version; use `fresh` after writing or prior to acting on a location that must
reflect recent edits. See the [concurrent-agent execution model and benchmark](docs/performance-mixed.md).

Storage policy and retrieval algorithm can be set independently:

```sh
mvec "where is the parser?" --consistency auto --mode auto
mvec "where is the parser?" --consistency snapshot --mode exact
```

`--consistency auto` delegates when to wait for publication and how to use
reader mappings to the storage controller. `--mode auto` delegates the
algorithm and its latency–recall trade-off to the query planner. Use
`--mode exact` for guaranteed exact ranking. Either setting can be used
with a fixed policy on the other axis. The storage tiers describe reader
residency and resource use; either tier can run any result algorithm. See
the [adaptive search design](docs/adaptive-search.md),
[storage workload results](docs/performance-storage-auto.md), and
[algorithm replay results](docs/performance-dynamic.md).

### Manage the daemon

| Command | Behavior |
| --- | --- |
| `mvec daemon start` | Start the project daemon in the background and wait until it accepts requests. Reuse an already running daemon. |
| `mvec daemon status` | Inspect the daemon without starting it. Reports the lifecycle state and, when available, the PID and whether it is running in the background. Add `--format json` for scripts. |
| `mvec daemon stop` | Gracefully stop this project's daemon, foreground or background, and wait for it to release the index. Succeeds if already stopped. |
| `mvec daemon stop --hold` | Stop and keep automatic activation off for this project until an explicit start, restart or foreground launch. |
| `mvec daemon restart` | Stop the existing daemon and start a background instance using the current configuration. Also starts a stopped daemon. |
| `mvec daemon logs --lines 50 --follow` | Show the last 50 lines and follow the latest background run's diagnostics. Omit `--follow` for a one-time view. |
| `mvec daemon foreground` | Run in the terminal, with diagnostics on stderr. Equivalent to `mvec serve`; use it under a service supervisor. |

Each command accepts `--project DIR`. `mvec status` remains the index-status
command and can activate the daemon, as can explicit indexing, search and
MCP tool calls.
`stop` ends the current instance; the next index command can start a new one.
Use `stop --hold` when other CLI or MCP clients should leave the daemon stopped.
After upgrading, restart any MCP adapters still running an earlier mvec
binary so they honor the hold.
For a service managed by a supervisor, use the supervisor to restart or
disable it.

The background daemon respects `[daemon].idle_seconds` whether started by
`daemon start` or activated on demand. The default is 15 minutes without
client activity; set it to `0` for a persistent background process. A
graceful stop gives active requests 10 seconds to finish before requesting
cancellation and gives the final update a separate 10-second budget.
`stop` reports a timeout if the daemon still owns the index after the
command's wait deadline. Native work that already holds the index can take
longer to return; use `daemon status` and `daemon logs` to see the state.
A restart leaves pending changes for the replacement to reconcile on its
first search, using the current settings and credentials. A stop after a
project configuration edit also skips the final update under the
superseded settings.

Background diagnostics are in `.mvec/daemon.log`. Use local storage: only the
daemon opens the SQLite database, which uses WAL shared memory. Set
`MVEC_TELEMETRY_DIR="$PWD/.mvec/telemetry"` before starting the daemon and
clients for [local request traces](docs/telemetry.md).

### Search within paths

The first positional argument is the semantic query. Additional positional
arguments restrict the search to the union of matching project paths:

```sh
mvec "performance test results" docs src
mvec search "database locking" '^docs/.*\.md$' 're:^src/(Store|Indexer)'
mvec "where is this reported?" 'path:docs/example[1].md'
```

Literal paths match the file itself or the directory's descendants, so
`docs` includes `docs/guide.md` and excludes `docs-extra/guide.md`. A regular
expression matches slash-separated paths relative to the project root.
Quote an expression to pass it intact through the shell; use `re:` to force
regular-expression interpretation or `path:` for a literal name containing
metacharacters. A scope applies to the eligible paths in the committed index.
Use `--consistency fresh` to wait for observed changes to ignore rules.

Scoped retrieval ranks within the selected files before applying
`--top-k`. It currently uses exact similarity inside the scope and reports
`mode: "exact"`; the freshness policy remains independent. The usual
algorithm planner still runs for unscoped queries. HTTP and MCP expose the
same optional `paths` string array.

### Update the index explicitly

```sh
mvec index
mvec index --project /path/to/project --format json
```

`mvec index` scans eligible workspace files, reuses unchanged embeddings
and waits for the update to commit before reporting file, chunk and vector
counts. It applies the project's ignore rules and removes deleted files from
the index. It uses document embeddings only for new content that needs one;
query embedding and ranking are separate search operations. This is useful
after a checkout or before measuring warm searches. The daemon stays
available under its existing idle policy, and algorithm `auto` still learns
from real searches. `mvec status` remains an inspection command.

Use `mvec search index` to search for the literal word `index`.

### Read a result

Interactive `search` defaults to ranked, highlighted `path:line[-line]`
locations followed by cosine similarity scores. Add `--format text` for
short previews, or `--chunk` for complete multiline chunks from the searched
index, with a location heading for each hit:

```sh
mvec "Where is native IR lowering implemented?" --top-k 3 --chunk
mvec read 'src/compiler.c:34-62'
mvec read 'docs/design notes.md' 12 28
```

`read` reads the current file directly and uses one-based inclusive lines.
Use `--chunk` to see the version returned by the search instead; a
`snapshot` result can point to an older file version. Paths passed to
`read` are relative to the project root (or the current directory when run
outside an initialized project). `mvec search QUERY` remains available, and
`mvec -- QUERY` treats a command name as a literal query.

Redirected search output still defaults to full JSON, so existing scripts
work unchanged.
Use `--format json` to request that format explicitly or `--format compact`
for plain, uncolored locations. Terminal styling honors
[`NO_COLOR`](https://no-color.org/) and `--color auto|never|always`.

## Configuration

`mvec init` creates `.mvec/config.toml` without replacing existing settings.
The next client request picks up edits automatically in background mode.
If you run `mvec serve` explicitly, restart it to apply edits. Keep `.mvec/`
out of version control.

| Section | Setting | Meaning |
| --- | --- | --- |
| `daemon` | `idle_seconds` | Background idle timeout, 900 seconds by default. Set to 0 for no idle retirement. |
| `http` | `listen`, `token_env` | Optional HTTP query service. Omit the listener for local IPC only. See [HTTP and service setup](docs/http.md). |
| `embedding` | `provider`, `model`, `dimensions` | Provider, document embedding model and output dimensions. The default is OpenRouter with `mongodb/voyage-code-4` (1024 dimensions). |
| | `query_model` | Optional, defaults to the document model. Distinct models are accepted only within the compatible general-purpose Voyage 4 family, at the same dimension. |
| | `route` | OpenRouter upstream slug (pinned). |
| | `api_key`, `api_key_file`, `key_env` | Embedding API credential. See [credential sources](#embedding-credentials) below. |
| | `batch_size`, `endpoint` | Maximum inputs per embedding request. An optional HTTPS endpoint overrides the provider URL; loopback HTTP is supported for local testing. |
| | `document_parallelism` | Concurrent document batches (4 by default); use 1 for providers requiring serial submissions. |
| | `query_cache_entries`, `query_cache_bytes`, `query_cache_seconds` | Query vector cache limits per daemon: 128 entries, 2 MiB of payload, and five minutes per entry by default. Zero entries sends each query to the provider; a zero byte or time limit retains only in-flight sharing. |
| `search` | `mode`, `train_min_vectors` | `exact`, Vec1 IVF `ann`, `hnsw`, or algorithm `auto` (generated default). The response reports the algorithm actually used. |
| | `probe`, `candidates`, `hnsw_ef` | IVF probe fraction, raw candidate multiplier, and HNSW search effort. Algorithm auto chooses its own operating point. |
| | `consistency` | `fresh` waits for pending indexing; `snapshot` reads committed rows after initialization; storage `auto` (generated default) gives likely updates a short deadline and manages read-side resources. |
| | `top_k` | Default result count across clients, 10. Clients can request 1–100 results explicitly. |
| | `reader_parallelism` | Simultaneous SQLite ranking reader limit for fixed storage policies, 1–32. The default 0 selects up to four readers within the process CPU allocation. Storage auto treats the setting as a starting hint and adjusts to observed queue and service costs. |
| | `overlap_query` | Start a query embedding while documents are refreshed (default true). Set false to send the query only after a successful refresh. |
| | `mmap_bytes` | SQLite memory-map window per ranking reader, from 0 (default) to 268435456 bytes. Storage auto can choose another effective window. |
| `index` | `chunk_chars`, `max_file_bytes`, `reconcile_seconds` | Target characters per chunk, per-file byte limit, and elapsed time after which the next index update does a recovery scan. The interval itself starts no work. |
| | `chunking` | `line` (default) keeps canonical line-based boundaries. `stable` reuses identical decoded text around local edits and rebases chunk locations. It keeps existing unchanged indexes and can produce different chunk boundaries on edited files. |
| | `exclude` | Extra basename patterns (`*` and `?`) matched against any path component. |
| | `respect_ignore_files` | Read repository ignore files while walking. Enabled in newly generated configurations. An existing configuration that omits this setting retains its previous file scope. |
| | `retired_cache_bytes` | Inactive embedding payload retained for recent rewrites and reverts (8 MiB by default); active vectors remain searchable regardless of this budget. |

Existing configurations retain their settings. A hand-written or earlier
configuration that omits either search setting retains the historical
`exact` or `fresh` fallback; set both values to `"auto"` to opt in.

### Embedding credentials

In the existing `[embedding]` section of `.mvec/config.toml`, choose one
explicit source:

```toml
# Option 1: a file containing just the key, on one line.
api_key_file = ".mvec/embedding.key"

# Option 2: the literal key in this project-local configuration.
# api_key = "your-provider-key"
```

`api_key_file` accepts a path relative to the project root or an absolute
path. Prefer a file under `.mvec/` or outside the project, including targets
of symlinks used for rotation. The daemon excludes the configured key file
and its resolved target from indexing when it loads the configuration.
Give credential files and the project configuration user-only permissions.
Apply edits or rotate a key file with `mvec daemon restart`; changing only
the credential keeps the existing embedding space and stored vectors.

Either explicit setting takes precedence over the environment. With both
omitted, the daemon reads `key_env` or the provider's default variable
(`OPENROUTER_API_KEY` or `VOYAGE_API_KEY`). For an existing variable named
`API_KEY`, set `key_env = "API_KEY"` and export it before starting the daemon.
An automatically started daemon inherits the environment of the CLI or MCP
adapter that launches it.

### Provider and index scope

For direct Voyage, replace the embedding section with:

```toml
[embedding]
provider = "voyage"
model = "voyage-4-large"
query_model = "voyage-4-lite"
dimensions = 1024
batch_size = 32
```

The general-purpose Voyage 4 models share a vector space; the separately
trained `voyage-code-4` does **not** share it. Use the same code model on both
sides for code search. Changing the document model, provider, endpoint, route,
or dimensions invalidates the stored embedding space; changing only a
compatible query model does not. See [MongoDB's compatibility rules](https://www.mongodb.com/docs/vector-search/query/aggregation-stages/vector-search-stage/).

The daemon indexes UTF-8 and BOM-identified UTF-16 text, skipping binaries,
symlinks/reparse points, and the default exclusions `.mvec`, `.git`, `.hg`,
`.svn`, `.temp`, `node_modules`, `bin`, `obj`, `.env`, `.env.*`, and
`*.env`. The daemon sends selected chunks and user queries to the configured
embedding provider. The index and cached embeddings live under `.mvec/`.

With `[index].respect_ignore_files = true`, the walker prunes ignored
directories and applies cascading rules in precedence order:
`.rgignore`, `.ignore`, `.gitignore`, then repository `.git/info/exclude`.
Project-local `.gitignore` rules also work in standalone projects.
Within one priority the closest scope and last matching rule win. A negation
can reinclude a file inside a traversed directory, but cannot reopen a pruned
directory. These rule files are controls rather than search documents.
The walker, like ripgrep, applies rules to tracked and untracked paths alike;
user-global Git excludes are outside the project policy. Built-in exclusions
and `index.exclude` always win. See the [ripgrep guide](https://github.com/BurntSushi/ripgrep/blob/master/GUIDE.md)
and [Git pattern reference](https://git-scm.com/docs/gitignore).

### Upgrading from a release with document summaries

The summary commands, tools and account integration have been removed.
Existing projects can keep their vector index. Old `[summary]` tables in
TOML are ignored; old database tables and account files remain untouched.

## Clients

Use `mvec mcp --project /path/to/project` as an MCP stdio server command.
It exposes `mvec_search` and `mvec_status`. Tool calls start
the daemon as needed; a parked MCP connection does not keep it alive. See the
[IPC contract](docs/ipc.md) for SDKs and direct clients.
Add `--format compact` to the MCP server arguments to use plain-text tool
results (locations only for search) instead of the default JSON result body.

## Build and run the journey

Install the .NET 11 SDK, CMake, and the platform compiler/linker for
[Native AOT](https://learn.microsoft.com/dotnet/core/deploying/native-aot/)
(Clang on Linux/macOS; Visual Studio C++ tools on Windows).
Local builds and CI use the SDK policy in [`global.json`](global.json).
Build on the deployment OS and architecture. No CUDA/BLAS installation is
needed; Vec1 uses CPU SIMD on supported hardware.

```sh
dotnet publish src/Mvec/Mvec.csproj -c Release -o .temp/publish
dotnet run --project tests/Mvec.Journey -c Release -- "$PWD/.temp/publish/mvec" "$PWD/.temp/j"
```

On Windows pass the absolute path to `mvec.exe`. The journey runs the
published daemon and clients against loopback providers: no accounts, keys,
or paid requests are needed. GitHub Actions runs the same journey on Linux,
Windows and macOS. See [architecture notes](docs/architecture.md),
[benchmark commands](benchmarks/README.md), and the
[measured performance comparison](docs/performance.md), including
[ignore-aware discovery](docs/performance-discovery.md),
[HTTP transport](docs/performance-http.md),
[large local source corpora](docs/performance-real-corpora.md) and
[incremental edits](docs/performance-incremental.md).
