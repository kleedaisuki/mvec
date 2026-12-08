# HTTP transport and default daemon cost

The optional HTTP listener runs Kestrel's HTTP/1 parser and socket transport
directly. The project already owns signal handling, configuration, tracing,
request dispatch, and graceful shutdown. Using the transport's
`IHttpApplication<IFeatureCollection>` interface avoids building a second host
or creating a full HTTP application context per request. With no
`[http].listen`, the daemon starts only its local IPC listener.

On the Debian 13 Linux x64 development VM, .NET SDK 11.0.100, restricted to
CPUs 4 and 5, each mode alternated order on 80 `mvec --help` launches and 20
background daemon starts with HTTP **disabled**. Daemon readiness includes
process startup through the first successful IPC `status` response, polled at
1 ms. The SQLite database is new and no files or query embeddings are
submitted. PSS is the daemon's proportional set size from Linux
`smaps_rollup` immediately after its first successful status.

| Native AOT variant | Executable size (MiB) | Help p50 (ms) | Daemon ready p50 (ms) | Daemon PSS p50 (MiB) |
| --- | ---: | ---: | ---: | ---: |
| Original release (`36846ff`) | 9.18 | 7.87 | 44.27 | 11.46 |
| New source with HTTP removed for the experiment | 9.79 | 8.50 | 42.92 | 13.60 |
| New source, direct Kestrel | 11.42 | 8.99 | 43.85 | 14.72 |
| Earlier candidate using `WebApplication.CreateSlimBuilder` | 14.10 | 11.51 | 46.14 | 17.41 |

Executable lengths omit native SQLite libraries, Vec1, and debug symbols.
The direct Kestrel and no-HTTP ablation share the same application source and
build settings apart from removing the optional host and framework reference.
The earlier generic-host candidate predates other integration changes, so its
row is a directional comparison. These measurements describe
CLI and disabled-listener costs rather than networked search latency.

An enabled-listener probe alternated 250 calls per transport to the same daemon
and confirmed the full ranked envelopes matched. A previously indexed
three-file generated project and a repeated exact query exercised the
cached-response path. Python used one HTTP/1 keep-alive connection or a
fresh Unix-domain socket per IPC round trip. HTTP measured 0.45 ms p50 /
1.09 ms p95, and local IPC measured 0.32 ms p50 / 0.71 ms p95. This measures
transport overhead with no embedding call in the timed requests, not
uncached retrieval latency or throughput.
