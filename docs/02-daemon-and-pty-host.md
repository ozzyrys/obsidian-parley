# 02 — Daemon, Process Lifecycle, and PTY Host

Related specifications:
- System invariants & topology: [`00-overview.md`](./00-overview.md)
- Thread persistence & anchor reconciliation: [`01-storage-and-anchoring.md`](./01-storage-and-anchoring.md)
- Agent CLI verbs, batch handoff & MCP tools: [`03-handoff-and-agent-protocol.md`](./03-handoff-and-agent-protocol.md)

---

## 1. Single-Executable Operating Modes

The backend ships as a single self-contained `.NET 11` executable (`parley` / `parley.exe`) compiled with `PublishSingleFile=true` and `PublishReadyToRun=true`. Using one binary eliminates version skew between the background daemon, the CLI commands invoked by terminal agents, and the optional MCP server.

| Invocation | Mode | Transport | Lifecycle |
| :--- | :--- | :--- | :--- |
| `parley serve [--idle-timeout <sec>]` | **Daemon Host** | `127.0.0.1:<ephemeral>` HTTP/1.1 + WebSocket | Long-lived background process owning `ICommentStore`, file watchers, and active PTY child processes. |
| `parley <verb> [args]` (e.g., `batch get`, `thread reply`, `thread suggest`, `thread resolve`, `thread list`) | **Thin CLI Client** | Loopback HTTP to `serve` using `runtime.json` | Short-lived (<25 ms startup via ReadyToRun); formats output as compact agent-friendly text or `--json`. Auto-spawns `serve` if not running. `thread resolve`/`reopen` are agent-role and only succeed on threads the agent itself created (see guardrail below). |
| `parley mcp [--vault <id-or-path>]` | **MCP Server** | `stdio` JSON-RPC (`ModelContextProtocol` SDK) | Spawned on demand by MCP-capable agents; proxies all reads/mutations over loopback HTTP to the single `serve` authority so active Obsidian UI tabs receive live WebSocket events. |

All JSON serialization across `runtime.json`, REST payloads, WebSocket envelopes, and `.threads.json` uses source-generated `System.Text.Json` (`JsonSerializerContext`) with explicit `[JsonPropertyName("...")]` attributes on every property.

---

## 2. Daemon Lifecycle, Discovery, and Security

### 2.1 Runtime Discovery Lockfile (`runtime.json`)

Each Obsidian vault gets its own daemon: the plugin launches `parley serve --app-data <vault>/.parley/daemon`, so runtime state lives inside the vault next to `.parley/threads/` (per-root `runtime.lock` gives per-vault mutual exclusion; two windows on one vault share that daemon). A manual `parley serve` without `--app-data`/`PARLEY_APPDATA_DIR` falls back to the user-scoped OS default. On startup, `parley serve` acquires an OS-level exclusive named mutex / file lock (`runtime.lock`) so concurrent startups serialize cleanly, binds Kestrel to `127.0.0.1` on port `0` (OS-assigned ephemeral port), generates a 256-bit cryptographic bearer token (`RandomNumberGenerator.GetBytes(32)` base64url-encoded), and atomically writes `runtime.json` with user-only ACLs (`0600` on Unix; current-user DACL on Windows):

- **Plugin-launched (default)**: `<vault>/.parley/daemon/runtime.json`
- **Manual serve — Windows**: `%LOCALAPPDATA%\Parley\runtime.json`
- **Manual serve — macOS**: `~/Library/Application Support/Parley/runtime.json`
- **Manual serve — Linux**: `${XDG_RUNTIME_DIR:-~/.local/share}/parley/runtime.json`

```json
{
  "protocol_version": 1,
  "binary_version": "0.1.0",
  "pid": 28412,
  "host": "127.0.0.1",
  "port": 54918,
  "token": "r9xK2vP8mN4qL7wZ1cT6yB3hF5jD0sA8uE2gH9kM4pQ",
  "started_at_utc": "2026-11-11T09:15:02.418Z"
}
```

### 2.2 Loopback-Only Security Boundary

- **Network binding**: Kestrel binds exclusively to `IPAddress.Loopback` (`127.0.0.1`). Remote network interfaces are never exposed.
- **Bearer authentication**: Every REST request requires `Authorization: Bearer <token>`. Browser/Electron `WebSocket` connections pass the token via `Sec-WebSocket-Protocol: parley.v1, bearer.<token>` (avoiding token leakage in query strings or server logs) or an initial one-time ticket issued via `POST /v1/ws-tickets`.
- **Origin enforcement**: Kestrel middleware rejects requests carrying a browser `Origin` header unless `Origin` matches `app://obsidian.md` or lacks `Origin` (non-browser CLI client). This blocks cross-site WebSocket hijacking (CSWSH) and localhost CSRF from arbitrary browser tabs.
- **Vault scoping**: Vault roots must first be registered via `POST /v1/vaults/register`, which assigns a deterministic `vault_id` (SHA-256 prefix of canonical vault path). File paths in subsequent requests are strictly validated as relative paths confined beneath the registered vault root (canonicalized `Path.GetFullPath` + symlink-escape rejection).

### 2.3 Lazy Startup, Reload Survival, and Graceful Shutdown

```mermaid
sequenceDiagram
    participant Plugin as Obsidian Plugin
    participant Lock as runtime.json + runtime.lock
    participant Daemon as parley serve
    participant PTY as Active PTY (omp / claude)

    Plugin->>Lock: Read runtime.json
    alt Missing, dead PID, or /v1/health fails
        Plugin->>Daemon: Spawn detached `parley serve` (CreateNoWindow)
        Daemon->>Lock: Acquire runtime.lock, write runtime.json
    end
    alt protocol_version mismatch
        Plugin->>Daemon: POST /v1/admin/drain-or-upgrade
    end
    Plugin->>Daemon: WS /v1/events (vault_id)
    Plugin->>Daemon: GET /v1/pty/sessions (vault_id)
    Note over Plugin,PTY: User reloads Obsidian plugin or switches workspace
    Plugin--xDaemon: WebSocket disconnects
    Note over Daemon,PTY: PTY keeps running and stdout stays buffered in the C# ring buffer
    Plugin->>Daemon: Reconnect WS /v1/pty/{session_id}/stream?replay=true
    Daemon-->>Plugin: Replay ring buffer + live PTY stream
```

1. **Automatic lazy startup**: When **Parley** loads (or when `parley <verb>` runs in an external terminal), it inspects `runtime.json` and probes `GET /v1/health`. If absent or unreachable, it spawns `parley serve` detached (`detached: true`, `stdio: 'ignore'`, `windowsHide: true`) and polls `runtime.json` with 50 ms backoff (timeout 3 s).
2. **Survival across Obsidian reloads**: Stopping or hot-reloading **Parley** (`Plugin.onunload()`) closes its WebSockets **without** sending `SIGTERM` to `parley serve` or killing PTY sessions. Active `omp`, `pi`, `copilot`, or `claude` turns continue uninterrupted, and agents can still invoke `parley thread reply` / `parley thread suggest` against the daemon while Obsidian's UI is reloading.
3. **Idle & orphan reclamation**:
   - The daemon tracks two liveness counters: connected WebSocket clients (`active_ws_count`) and live child PTY processes (`active_pty_count`).
   - While `active_pty_count > 0` or `active_ws_count > 0`, the daemon never exits on idle.
   - **Open-PTY caveat (intentional)**: the daemon stays alive while any PTY session is open BY DESIGN — an abandoned interactive shell (or a long-running agent turn) pins the daemon past the idle timeout. Killing it would destroy the user's terminal state and any in-flight work, so this is deliberate rather than a leak (review §9.3 decision 4c).
   - Once `active_ws_count == 0 && active_pty_count == 0` continuously for `idle_timeout` (default `60s`), the daemon flushes stores, deletes `runtime.json`, releases `runtime.lock`, and exits cleanly with code `0`.
   - On daemon crash or `SIGKILL`, child PTYs are cleaned up by OS job management when appropriate: on Windows, optional per-PTY close handles are owned by the daemon (using a non-kill-on-close Job Object only if orphan survival is disabled, defaulting to `JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE` so crashed daemons never leak invisible runaway agent processes); on Unix, child shells receive `SIGHUP` automatically when the master PTY fd closes.

---

## 3. Cross-Platform PTY Host Architecture

### 3.1 Native OS Pseudo-Terminal Backends

The `Pty` module defines `IPtySession : IAsyncDisposable` implemented directly over OS primitives via source-generated `[LibraryImport]`, avoiding external C++ shims:

| Aspect | Windows (`ConPtySession`) | macOS / Linux (`PosixPtySession`) |
| :--- | :--- | :--- |
| **PTY Creation** | `CreatePipe` (in/out pairs) -> `CreatePseudoConsole(size, hInputRead, hOutputWrite, 0, out hPC)` (Windows 10 1809+ / Win11). | `openpty(&masterFd, &slaveFd, null, &termios, &winsize)` + `posix_spawnp` / `fork` + `setsid` + `ioctl(TIOCSCTTY)`. |
| **Child Spawn** | `InitializeProcThreadAttributeList` with `PROC_THREAD_ATTRIBUTE_PSEUDOCONSOLE` + `CreateProcessW` (`EXTENDED_STARTUPINFO_PRESENT`). | Child dups `slaveFd` to `0, 1, 2`, closes fds `>= 3` (`close_range` / `FD_CLOEXEC`), `execvp` target shell. |
| **Default Shell** | `pwsh.exe -NoLogo` (fallback `powershell.exe`, `cmd.exe`, or configured `wsl.exe -d <distro> --cd <wslPath>`). | `$SHELL -l` (typically `/bin/zsh` on macOS, `/bin/bash` or `/bin/zsh` on Linux). |
| **Resize** | `ResizePseudoConsole(hPC, new COORD { X = cols, Y = rows })`. | `ioctl(masterFd, TIOCSWINSZ, ref winsize)` (delivers `SIGWINCH` to foreground process group). |
| **Termination** | Close ConPTY (`ClosePseudoConsole`), wait up to 2 s for process exit, then `TerminateProcess` on process tree if stuck. | Close `masterFd` / send `SIGHUP` to `-pid` process group, wait 2 s, escalate to `SIGTERM` -> `SIGKILL`. |

### 3.2 Agent Environment Injection

Every spawned PTY inherits the user's shell environment (preserving `PATH`, SSH agent sockets, API keys, and CLI auth tokens) augmented with deterministic daemon context variables so `parley` and Agent Skills require zero manual flags:

| Environment Variable | Value | Purpose |
| :--- | :--- | :--- |
| `TERM` / `COLORTERM` | `xterm-256color` / `truecolor` | Full 24-bit ANSI TUI rendering in `@xterm/xterm`. |
| `PARLEY_DAEMON_URL` | `http://127.0.0.1:<port>` | Direct endpoint override (bypasses lockfile lookup if multiple sessions exist). |
| `PARLEY_DAEMON_TOKEN` | `<bearer-token>` | Authenticates `parley` child calls automatically. |
| `PARLEY_VAULT_ID` | `<vault_id>` | Scopes `parley` commands to the owning Obsidian vault without `--vault`. |
| `PARLEY_VAULT_ROOT` | `<abs-vault-path>` | Working directory root (converted via `wslpath` when launched in WSL mode). |
| `PARLEY_PTY_SESSION_ID` | `<pty_session_id>` | Identifies which terminal tab invoked `parley` for audit & UI attribution. |

**Trust boundary**: PTY children and everything they spawn are FULLY TRUSTED. `PARLEY_DAEMON_TOKEN` in their environment crosses no privilege boundary — the daemon, the plugin, and all PTY children run as the same OS user, and a child could already read the token from `runtime.json` or its own environment. Per-session token scoping was considered and deferred (review §9.3 decision 2); the token is not a security boundary between PTY sessions.

### 3.3 Binary WebSocket Framing (`/v1/pty/{session_id}/stream`)

Terminal traffic uses a dedicated **binary** WebSocket endpoint separate from the JSON domain event bus so high-throughput TUI redraws (e.g., streaming diffs or full-screen `omp` / `claude` animations) incur zero Base64 or UTF-8 validation overhead.

Every binary WebSocket message carries a **1-byte frame opcode prefix**:

| Opcode | Direction | Payload Encoding | Semantics |
| :--- | :--- | :--- | :--- |
| `0x00` | Client <-> Server | Raw PTY bytes (`ReadOnlyMemory<byte>`) | Client->Server: user keystrokes or pasted bytes written verbatim to PTY `stdin`. Server->Client: raw ANSI/VT byte stream read from PTY `stdout`. |
| `0x01` | Client <-> Server | UTF-8 JSON control frame | Out-of-band terminal control and lifecycle signaling on the same ordered stream. |

**Control Frame (`0x01`) Schema (`type` discriminator)**:
- Client -> Server:
  - `{"type":"resize","cols":120,"rows":38}` — invokes `ResizePseudoConsole` / `TIOCSWINSZ`.
  - `{"type":"signal","signal":"SIGINT"}` — sends interrupt/ctrl-c or requested POSIX signal.
  - `{"type":"ack","bytes":65536}` — flow-control watermark acknowledgement. The daemon pauses outbound writes for a client once unacknowledged in-flight bytes exceed `512 KiB` and resumes below half that; acks are required during replay too.
- Server -> Client:
  - `{"type":"replay_start","buffered_bytes":41820,"cols":120,"rows":38}` — precedes ring-buffer replay on reconnect.
  - `{"type":"replay_end"}` — marks transition from historical replay to live output.
  - `{"type":"exited","exit_code":0}` — child shell terminated; session transitions to `exited`.

**Slow-consumer policy**: the daemon never blocks the PTY read loop on a slow client. Each subscriber owns a bounded delivery queue (~3 MiB); a client that stops reading or acking fills its queue and is dropped (connection aborted). Missed output is not lost — the ring buffer retains it and the client recovers by reconnecting with `?replay=true` (see §3.4). Healthy co-subscribers of the same session are unaffected.

### 3.4 Scrollback Ring Buffer & Reconnection Replay

Each `IPtySession` owns a pre-allocated circular byte buffer (`PtyRingBuffer`, default `2 MiB` per session, `ArrayPool<byte>`-backed, zero per-read heap allocations):

1. A dedicated async read loop copies chunks from the OS PTY pipe into a reusable `byte[16384]` buffer, appends the slice into `PtyRingBuffer` under a lightweight `Lock`, and broadcasts a `0x00`-prefixed binary WebSocket frame to attached subscribers.
2. **UTF-8 / CSI boundary safety**: When the circular buffer wraps and evicts oldest bytes, replay advances its start offset to the next valid UTF-8 lead byte (skipping `10xxxxxx` continuation bytes) and avoids starting mid-CSI escape sequence (`ESC [` ... final byte `0x40..0x7E`), preventing garbled glyphs at the top of reconnected xterm tabs.
3. On Obsidian workspace reload, **Parley** enumerates `GET /v1/pty/sessions?vault_id=<id>`, remounts `@xterm/xterm` tabs for all living sessions, connects with `?replay=true`, writes the bracketed `replay_start`..`replay_end` `0x00` frames into `xterm.write(...)`, and fits dimensions to the current pane.

---

## 4. REST + WebSocket Event Bus Contract

### 4.1 REST API Surface (`http://127.0.0.1:<port>/v1`)

All request and response bodies are UTF-8 JSON (`application/json`) using `snake_case` explicit `[JsonPropertyName]` fields. Mutating endpoints accept an optional `Idempotency-Key` header.

| Method & Route | Caller | Purpose |
| :--- | :--- | :--- |
| `GET /v1/health` | Plugin, CLI | Returns `protocol_version`, `binary_version`, `pid`, `uptime_sec`, `active_pty_count`. |
| `POST /v1/vaults/register` | Plugin, CLI | Registers canonical vault path and storage mode; returns `vault_id` and active config. |
| `GET /v1/vaults/{vault_id}/threads` | Plugin, CLI | Lists thread summaries across the vault (filterable by `?file=<relpath>&status=open\|pending_agent\|resolved`). |
| `GET /v1/vaults/{vault_id}/files/{*relpath}` | Plugin, CLI | Returns full `.threads.json` document for a file, reconciling anchor drift against current disk bytes on read. |
| `POST /v1/vaults/{vault_id}/threads` | Plugin, CLI | Creates a new thread (`anchor` + initial draft or published comment). |
| `POST /v1/vaults/{vault_id}/threads/{thread_id}/comments` | Plugin, CLI | Appends a user comment or agent reply (`author_kind`: `"user"` \| `"agent"`). |
| `POST /v1/vaults/{vault_id}/threads/{thread_id}/suggestions` | CLI, MCP | Attaches a structured replacement suggestion + precomputed `DiffPlex` hunks without modifying the vault file. |
| `POST /v1/vaults/{vault_id}/threads/{thread_id}/suggestions/{suggestion_id}/decision` | Plugin | `{"action":"accept"\|"reject"}`. On `"accept"`, verifies target span hash/anchor, atomically patches the vault file (or returns patch payload if an unsaved CM6 buffer owns the file), and marks suggestion `accepted`. |
| `POST /v1/vaults/{vault_id}/threads/{thread_id}/resolve` | Plugin, CLI | Marks thread `resolved` or `open` (reopened). **Guardrail:** an agent-role request only succeeds if the thread was created by an agent (authorship = first message's role); user-created threads can only be resolved/reopened by the user. |
| `POST /v1/vaults/{vault_id}/anchors/reconcile` | Plugin | Sends in-memory unsaved editor text for a path so daemon returns updated live anchor offsets without waiting for disk save. |
| `POST /v1/vaults/{vault_id}/batches` | Plugin | Creates an Orca-style review batch from selected `draft`/`open` thread IDs, marks them `pending_agent`, and optionally injects the handoff prompt into `target_pty_session_id`. |
| `GET /v1/vaults/{vault_id}/batches/{batch_id}` | CLI, Plugin | Full batch payload with file paths, anchors, surrounding context lines, and thread history (`parley batch get`). |
| `POST /v1/vaults/{vault_id}/files/rename` | Plugin | Relocates `.threads.json` sidecar(s) on file or folder rename/move and broadcasts `file.renamed`. |
| `POST /v1/vaults/{vault_id}/threads/{thread_id}/reanchor` | Plugin | Binds an orphaned/drifted thread to a new selection anchor and restores `status = "attached"`. |
| `GET /v1/pty/sessions` | Plugin, CLI | Lists active/exited PTY sessions (`?vault_id=<id>`). |
| `POST /v1/pty/sessions` | Plugin | Spawns a new PTY (`shell`, `cwd`, `cols`, `rows`, `env_overrides`, `label`). |
| `POST /v1/pty/sessions/{session_id}/inject` | Plugin, Daemon | Writes handoff prompt into PTY `stdin` using bracketed paste (`\x1b[200~...\x1b[201~`) + configurable submit keystroke (`\r`). |
| `DELETE /v1/pty/sessions/{session_id}` | Plugin | Terminates PTY session and disposes its scrollback buffer. |

### 4.2 Domain Event WebSocket (`/v1/events?vault_id=<id>`)

Obsidian plugin instances maintain one persistent text/JSON WebSocket per open vault. Every broadcast carries a monotonically increasing `seq` per `vault_id` so brief local reconnects can catch up (`?since_seq=<n>`) from a bounded 1,024-event ring without refetching all vault threads.

**Wire Envelope**:

```json
{
  "seq": 142,
  "timestamp_utc": "2026-11-11T09:24:18.104Z",
  "vault_id": "v_8f31c9a2",
  "event": "suggestion.added",
  "payload": {
    "file_path": "architecture/api-gateway.md",
    "thread_id": "thr_01JCF9X7K2",
    "suggestion_id": "sug_01JCFA1M9P",
    "author": "omp",
    "unread": true
  }
}
```

| Event Name | Trigger | Plugin Reaction |
| :--- | :--- | :--- |
| `hello` | Initial WS handshake | Confirms `current_seq`, active `vault_id`, and open `pty_sessions`. |
| `thread.created` | User or CLI creates thread | Inserts thread into `zustand` store; renders CM6 range mark, Excalidraw pin, or image region box. |
| `thread.updated` | Reply added, status changed (`pending_agent` / `resolved`), or unread flag toggled | Updates sidebar thread card and inline badge; highlights unread agent reply indicator. |
| `thread.deleted` | Draft discarded or thread deleted | Removes store entry and clears editor/canvas decoration. |
| `suggestion.added` | Agent runs `parley thread suggest` | Renders inline DiffPlex diff preview with **Accept** / **Reject** controls in thread popover and sidebar. |
| `suggestion.decided` | User accepts or rejects suggestion | Collapses diff card into accepted/rejected audit state; updates anchor `exact` text if accepted. |
| `anchors.reconciled` | Vault file changed on disk (`FileSystemWatcher`) or reconciled | Updates anchor `status` (`attached` \| `drifted` \| `orphaned`) and line/offset hints in open views. |
| `batch.updated` | Batch created, agent starts processing, or all items addressed | Updates batch progress pill in sidebar and terminal tab header. |
| `batch.dispatched` | Batch created (Phase 5) — payload carries the `BatchDispatchedPayload` summary (`batch_id`, `target_pty_session_id`, `thread_count`, `thread_ids`, `files`) | Consumed by headless consumers: `parley watch` NDJSON/`--exec`, MCP `wait_for_batch`, and `parley://vault/batches/latest` resource push. Plugin ignores it (uses `batch.updated`). |
| `thread.question_asked` | Agent posts a question with `notify_user = true` (Phase 5) — payload carries `{ thread_id, file_path, author_name, preview }` | Refreshes the thread in place and pops a clickable Obsidian `Notice` toast that jumps to the thread. |
| `pty.session_changed` | PTY spawned, title changed, or process exited | Updates terminal tab bar status indicator (`running` / `exited (code)`). |
