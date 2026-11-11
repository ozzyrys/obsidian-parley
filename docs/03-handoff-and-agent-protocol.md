# 03 — Handoff and Agent Protocol

Related documents:
- [00 — Overview](./00-overview.md)
- [01 — Storage and Anchoring](./01-storage-and-anchoring.md)
- [02 — Daemon and PTY Host](./02-daemon-and-pty-host.md)

---

## 1. Design Model: Orca-Style Batch Review

Rather than firing an LLM request on every individual comment keystroke, v1 uses an **explicit batch handoff loop**:

1. **Asynchronous Drafting**: The user reads notes, diagrams, and images at their own pace, queuing `1..N` comments or follow-up replies across one or multiple files (`pending_state = "draft"`).
2. **Single-Shot Dispatch**: Clicking **Send Batch to Agent** packages those drafts into an addressable batch (`bat_<ulid>`) and injects a compact pointer prompt into an interactive CLI agent terminal (`omp`, `pi`, `copilot`, `claude`, `codex`, etc.) hosted in the plugin's PTY panel.
3. **Structured In-Place Responses**: The CLI agent inspects the batch and posts replies, inline edit suggestions, or new threads through `parley` subcommands talking to the local .NET 10 daemon — **never mutating vault files directly** for review comments.
4. **Live Bi-Directional UI**: Daemon WebSocket events update Obsidian's sidebar cards and CodeMirror 6 / Excalidraw / Image overlays in real time.

---

## 2. End-to-End Batch Handoff Flow

```mermaid
sequenceDiagram
    autonumber
    actor User
    participant UI as Obsidian Plugin<br/>(React + CM6 + xterm.js)
    participant Daemon as .NET 10 Daemon<br/>(Kestrel + Batch + PTY)
    participant Store as ICommentStore<br/>(.threads.json)
    participant Agent as CLI Agent in PTY<br/>(omp / pi / claude / copilot / codex)

    Note over User,Store: Phase 1 — Draft Comments Across Vault Files
    User->>UI: Highlight text / shape / image region -> Save Draft
    UI->>Daemon: POST /v1/vaults/{vault_id}/threads (pending_state: "draft")
    Daemon->>Store: Atomic write .threads.json (vault untouched)
    Daemon-->>UI: WS event: thread.created (Batch Tray: N drafts)

    Note over User,Agent: Phase 2 — Stage & Dispatch Batch to PTY
    User->>UI: Click "Send Batch to Agent" (select PTY tab or spawn new)
    UI->>Daemon: POST /v1/vaults/{vault_id}/batches { target_pty_session_id, thread_ids[] }
    Daemon->>Store: Mark threads pending_state = "pending_agent", active_batch_id = bat_...
    Daemon->>Daemon: Render temp annotated/crop PNGs for any image_region anchors
    Daemon-->>UI: WS event: batch.dispatched
    Daemon->>Agent: PTY stdin: Bracketed Paste (\x1b[200~...prompt...\x1b[201~) + 40ms + \r

    Note over Daemon,Agent: Phase 3 — Agent Reads Batch & Responds via parley
    Agent->>Daemon: parley batch get bat_... (GET /v1/vaults/{vault_id}/batches/bat_...)
    Daemon-->>Agent: Structured context (anchors, surrounding lines, temp image paths)
    Agent->>Daemon: parley thread reply thr_... --body "..."
    Daemon->>Store: Append agent message, set pending_state = "idle"
    Daemon-->>UI: WS event: thread.updated (live reply + unread dot)
    Agent->>Daemon: parley thread suggest thr_... --replace "..." --body "..."
    Daemon->>Store: Store pending suggestion + compute DiffPlex spans
    Daemon-->>UI: WS event: suggestion.added (CM6 inline diff widget)

    Note over User,Store: Phase 4 — User Reviews In Place
    User->>UI: Click Accept on inline diff (or reply again for next batch)
    UI->>UI: Apply via CM6 transaction (preserves Undo stack)
    UI->>Daemon: POST /v1/vaults/{vault_id}/threads/thr_.../suggestions/sug_.../decision {"action":"accept"}
    Daemon->>Store: Mark suggestion accepted, shift downstream anchor offsets
```

### Step 1: Drafting Comments & Replies Across Files
- New comments and follow-up user replies default to `delivery_state: "draft"` and `pending_state: "draft"` (an immediate single-thread **"Send Now"** shortcut simply creates a 1-item batch).
- A persistent **Review Batch Bar** at the top of the comments pane displays `"4 drafts across 2 files"` with per-item checkboxes so the user can hold back unfinished notes if desired.

### Step 2: Target Session Selection
When clicking **Send Batch to Agent**, the user targets either:
- **Existing PTY Tab**: Any running terminal session in the Obsidian terminal view where an interactive agent (`omp`, `pi`, `copilot`, `claude`, `codex`) is waiting at its prompt.
- **New Agent Session**: Spawns a configured agent profile (e.g., `omp`, `claude`, `copilot`) with `cwd` set to `<vault-root>` and waits for PTY readiness before injecting the batch prompt.

### Step 3: Token-Efficient Prompt Formatting & PTY Stdin Delivery
Dumping full markdown files or raw `.threads.json` blobs into PTY stdin breaks TUI line editors, wastes context tokens, and corrupts terminal scrollback. Instead, the daemon writes an immutable batch manifest (`bat_<ulid>`) in memory/temp storage and injects a **compact pointer prompt** (~10–18 lines max):

```text
[Vault Review Batch bat_01jcda9r2t5y8u1i3o5p7a9s1d — 3 items across 2 files]
Files:
- specs/distributed-lock.md (2 threads: thr_01jcda8k..., thr_01jcda91...)
- diagrams/failover-flow.excalidraw.md (1 thread: thr_01jcda99...)

Run `parley batch get bat_01jcda9r2t5y8u1i3o5p7a9s1d` to inspect all anchored quotes, line context, and conversation history.
Respond in place using `parley thread reply` or `parley thread suggest`. You may resolve a thread only if YOU created it (e.g. a question the user has now answered) — never resolve threads the user created. Do NOT edit vault files directly unless explicitly asked in a comment.
```

#### PTY Injection Mechanics
Interactive TUIs (`omp`, Ink/React-based `claude` / `copilot`, Ratatui-based `codex`) distinguish pasted multi-line blocks from raw Enter keystrokes using **xterm Bracketed Paste Mode**:
1. Daemon writes `\x1b[200~` + UTF-8 prompt text (internal newlines normalized to `\n`, stripped of any stray `\x1b[201~`) + `\x1b[201~` to the ConPTY / Unix PTY master pipe.
2. Daemon awaits a **40 ms settle delay** (`Task.Delay(40)`) so the TUI's input parser exits paste state and commits the pasted block into its composer buffer.
3. Daemon writes `\r` (`0x0D`) to submit the prompt (configurable per agent preset via `auto_submit: true | false`; if `false`, the prompt sits staged in the agent's input box for the user to add extra instructions before pressing Enter).

---

## 3. Companion `parley` CLI Protocol & Reference

The single-file .NET 10 executable serves as both the background daemon (`parley serve ...`) and the fast loopback client invoked by CLI agents (`parley batch ...`, `parley thread ...`).

### Zero-Config Daemon Discovery & Auth

When the daemon spawns any PTY session (see [02 — Daemon and PTY Host](./02-daemon-and-pty-host.md)), it injects context environment variables into the child process environment:

| Variable | Example | Purpose |
| :--- | :--- | :--- |
| `PARLEY_DAEMON_URL` | `http://127.0.0.1:54918` | Loopback Kestrel endpoint |
| `PARLEY_DAEMON_TOKEN` | `r9xK2vP8...` (256-bit random base64url) | Ephemeral per-daemon-run bearer token |
| `PARLEY_VAULT_ID` | `v_8f31c9a2` | Deterministic vault identifier |
| `PARLEY_VAULT_ROOT` | `C:/Users/me/Documents/EngineeringVault` | Canonical vault root for relative path normalization |
| `PARLEY_PTY_SESSION_ID` | `pty_01JCF8...` | Owning PTY session ID for UI attribution |

In addition, the daemon prepends its own binary directory to the PTY child's `PATH`, guaranteeing `parley` resolves immediately inside `omp`, `pi`, `copilot`, `claude`, or `codex` without requiring global system `PATH` edits.

**External Terminal Fallback**: If an agent runs in an external terminal (Windows Terminal / iTerm2 / tmux) rather than the embedded Obsidian PTY, `parley` reads `<AppDataRoot>/runtime.json` (`0600` / user-ACL restricted) for `{ pid, host, port, token }` and walks upward from `cwd` to match `<AppDataRoot>/vaults/registry.json` and resolve `vault_id`.

### Command Signatures

All commands return concise, LLM-optimized plain text by default (minimizing JSON escaping overhead in agent context) and support `--json` for strict machine parsing. Non-zero exit codes print actionable single-line diagnostics to `stderr`.

```text
# 1. Inspect a dispatched review batch (primary agent entry point)
parley batch get <batch-id> [--context-lines <N=8>] [--json]

# 2. Query threads across the vault or a single file
parley thread list [--file <vault-relpath>] [--status open|resolved|all] [--pending] [--json]
parley thread get <thread-id> [--context-lines <N=12>] [--json]

# 3. Reply to a thread in place (clears pending_agent state)
parley thread reply <thread-id> --body <markdown>
parley thread reply <thread-id> --stdin

# 4. Propose an inline replacement (never touches vault file on disk)
parley thread suggest <thread-id> --replace <replacement-text> [--body <rationale>]
parley thread suggest <thread-id> --replace-file <temp-path> [--body <rationale>]
parley thread suggest <thread-id> --stdin [--body <rationale>]

# 5. Resolve (or reopen) a thread — agent-role; only succeeds on threads YOU created.
parley thread resolve <thread-id> [--body <closing-note>]
parley thread reopen <thread-id>
#    The daemon rejects agent-role resolution of user-created threads (400 agent_resolve_forbidden).

# 6. Agent-initiated proactive review comments (e.g., "review specs/auth.md and leave comments")
parley thread add --file <vault-relpath> \
    [--quote <exact-substring> [--prefix <str>] [--suffix <str>] [--line <int>]] \
    [--elements <el_id1,el_id2>] \
    [--region <x,y,w,h>] \
    --body <markdown> \
    [--suggest <replacement-text>]
```

> **Multi-line Quoting Ergonomics**: Because shell-escaping multi-paragraph Markdown with backticks and quotes is error-prone for LLMs on both bash and PowerShell, `thread reply`, `thread suggest`, and `thread add` accept `--stdin` (heredoc / pipe) and `--body-file` / `--replace-file` in addition to inline flags.

### Example `parley batch get` Output (Default LLM-Readable Format)

```text
BATCH bat_01jcda9r2t5y8u1i3o5p7a9s1d (2 items, vault: C:/Users/me/Documents/EngineeringVault)

=== [1/2] Thread thr_01jcda8k9w4x7v2m5n8p1q3r6s ===
File: specs/distributed-lock.md (line 42, status: open, anchor: markdown_text [attached])
Anchored Quote:
  "The lease expires after 30 seconds without heartbeat."
Surrounding Context (lines 38-46):
   38 | ## Lease Renewal
   39 |
   40 | Clients renew every 10s.
>> 42 | The lease expires after 30 seconds without heartbeat. If clock skew exceeds 5s,
   43 | fencing tokens reject stale writers at the storage layer.
Messages:
  [user @ 14:18:02]: Is 30s too aggressive when GC pauses coincide with region failover? Propose tighter fencing wording.

=== [2/2] Thread thr_01jcda99z1x2c3v4b5n6m7k8j9 ===
File: diagrams/architecture.png (status: open, anchor: image_region [x=0.245, y=0.612, w=0.180, h=0.095])
Vision Preview Files (read-only temp):
  Annotated Full: C:/Users/me/AppData/Local/Parley/tmp/batches/bat_01jcda9r.../thr_01jcda99...-annotated.png
  2x Region Crop: C:/Users/me/AppData/Local/Parley/tmp/batches/bat_01jcda9r.../thr_01jcda99...-crop.png
Messages:
  [user @ 14:19:40]: Does this retry arrow bypass the rate limiter?
```

---

## 4. Global Agent Skill Distribution (Zero Vault Footprint)

To keep v1 strictly zero-footprint inside the user's Obsidian vault, agent instructions MUST NOT be written into `<vault>/.claude/`, `<vault>/.github/`, or `<vault>/.agents/` by default.

Instead, on startup (or via **"Install / Update Global Agent Skill"** in plugin settings), the daemon writes a version-stamped `SKILL.md` to user-global skill discovery directories on the host machine:

| Discovery Path | Consuming CLI Agents |
| :--- | :--- |
| `~/.agents/skills/parley/SKILL.md` | Cross-agent standard (`codex`, `copilot`, `pi`, `omp`, Cursor/Windsurf) |
| `~/.omp/agent/skills/parley/SKILL.md` | `omp` user-level native skill registry |
| `~/.claude/skills/parley/SKILL.md` | `claude` (Claude Code) user-level skill registry |

- **Idempotent Updates**: The file header embeds `<!-- skill-version: 1.0.0 -->`; the daemon overwrites the file only when the embedded version differs from the running binary version.
- **Clean Uninstall**: Plugin settings include a single-click **"Remove Global Agent Skills"** action that deletes those three directories cleanly.

### Canonical `SKILL.md` Template

```markdown
---
name: parley
description: Use when a prompt references a Vault Review Batch (`bat_...`), thread IDs (`thr_...`), or asks to review/comment on Obsidian vault notes via `parley`.
---
<!-- skill-version: 1.0.0 -->

# Vault Comment & Review Protocol

## Core Rule
NEVER directly edit vault `.md`, `.excalidraw.md`, or image files when answering review threads unless a comment explicitly instructs you to apply changes directly on disk. Use `parley` to post replies and inline edit suggestions so the user can review diffs in Obsidian.

## Workflow for Review Batches (`bat_...`)
1. Run `parley batch get <batch-id>` to read all anchored quotes, line context, conversation history, and any annotated image paths.
2. Read full vault files only when broader document or cross-file context is needed beyond the snippet returned by `batch get`.
3. For questions or discussion:
   `parley thread reply <thread-id> --stdin <<'EOF'`
4. For wording, prose, or code-block improvements on `markdown_text` threads:
   `parley thread suggest <thread-id> --body "Short rationale" --stdin <<'EOF'`
   Pass ONLY the exact replacement for the `Anchored Quote` span on stdin (not the whole file or surrounding lines).
5. Resolve ONLY threads you created yourself (e.g. a question the user has now answered): `parley thread resolve <thread-id>`. Never resolve a thread the user created — the daemon rejects it.

## Proactive Document Review
When asked to review a vault file and leave inline comments:
`parley thread add --file "<vault-relpath>" --quote "<exact-unique-substring>" --body "<comment>" [--suggest "<replacement>"]`
```

---

## 5. Phase 2+ Protocol Extensions

The daemon's internal `ICommentService` and event bus are transport-agnostic, enabling two headless/structured extensions without changing `.threads.json` or Obsidian UI code:

### 5.1 `parley watch` — Continuous Autonomous Loop Mode
For background reviewer agents or custom automation scripts that should react to batches without PTY stdin paste injection:
- `parley watch [--auto-claim] [--json]` opens a persistent WebSocket stream to `/v1/events?vault_id=<id>`.
- Emits one NDJSON event per dispatched batch (`{ "batch_id": "bat_...", "thread_count": 3, "files": [...] }`) or invokes `parley watch --exec "<agent-headless-cmd> {batch_id}"` sequentially with single-flight backpressure.

### 5.2 `parley mcp` — `md-redline`-Style Stdio MCP Server
Built with the official C# `ModelContextProtocol` SDK over `stdio`, `parley mcp` runs as a lightweight stdio bridge forwarding calls to the active per-vault daemon over loopback HTTP/WebSocket:

| MCP Tool | Behavior | Blocking Mode |
| :--- | :--- | :--- |
| `get_review_batch` | Structured equivalent of `parley batch get` | Non-blocking |
| `list_threads` / `get_thread` | Query open, pending, or file-scoped threads | Non-blocking |
| `reply_thread` / `suggest_edit` / `create_thread` / `resolve_thread` | Create replies, diff suggestions, or new anchored comments; `resolve_thread` is authorship-gated (agent-created threads only) | Non-blocking |
| `ask_question` | Creates or appends an agent question thread on a specific passage/diagram, pops a toast in Obsidian, and **awaits** the user's in-thread reply | **Blocking** (`TaskCompletionSource` tied to WS `thread.updated`, cancellable via MCP `notifications/cancelled`) |
| `request_review` | Submits 1..N inline `suggestion` items across a spec and **blocks** until the user clicks **Accept** / **Reject** (or replies with counter-feedback) on every item, returning `{ accepted, rejected, user_feedback[] }` | **Blocking** (`md-redline` redline-approval loop) |
