# HTTP search service

The HTTP listener is optional and serves the same project index as the CLI,
MCP and local IPC. Add this to the project's `.mvec/config.toml`:

```toml
[http]
listen = "127.0.0.1:8765"
```

Run `mvec serve --project /path/to/project` for foreground operation, or
`mvec daemon start --project /path/to/project` for background operation.
Supply [embedding credentials](../README.md#embedding-credentials) in the
project configuration or daemon environment. Background operation follows
the project's idle policy; set `[daemon].idle_seconds = 0` to keep it
available between requests. Attaching an HTTP client does not start a
stopped daemon. A service supervisor should run foreground `serve` directly.

```sh
curl -fsS http://127.0.0.1:8765/status
curl -fsS http://127.0.0.1:8765/search \
  -H 'Content-Type: application/json' \
  -d '{"query":"where is the parser?","top_k":5,"consistency":"snapshot"}'
```

POST `/search` takes `query` plus optional `top_k`, `mode`, `consistency`,
`locations_only` and a `paths` array of literal paths and regular
expressions. GET `/status` reports index state without doing index
work. The response is the same `{"ok":true,"result":...}` /
`{"ok":false,"error":...}` envelope as [local IPC](ipc.md). Branch on
`error.code` to distinguish a rejected query from a failed index update or
an unavailable embedding provider. Requests carry no project ID: the listener
selects the project. Omitted values use the project's defaults.

The listener is plain HTTP. For remote use, prefer forwarding the loopback
port via SSH or terminating TLS at a reverse proxy. To require authentication,
set `token_env = "MVEC_HTTP_TOKEN"` in `[http]` and export that variable
before starting the daemon. Clients then send `Authorization: Bearer <token>`.
An explicit non-loopback listener requires this setting. Keep the token in
the process environment. The plaintext listener itself provides no TLS.

## Linux user service

For supervision, a user unit can run the exact same foreground server.
For example, save this as `~/.config/systemd/user/mvec-project.service` and
adapt the executable and project paths:

```ini
[Unit]
Description=mvec semantic index

[Service]
ExecStart=%h/.local/bin/mvec serve --project %h/project
EnvironmentFile=%h/.config/mvec/project.env
Restart=on-failure

[Install]
WantedBy=default.target
```

Put the embedding key and, when needed, the HTTP token in the environment
file. Use `systemctl --user enable --now mvec-project.service` to start it
with the user manager. Restart the service after editing project configuration
or rotating its environment file. A user manager that must run outside login
sessions needs systemd user lingering on that host.
