# 00 — Architecture Overview

These documents describe the architecture and design targets, including planned capabilities. See the [README](../README.md) for the current release and supported platforms.

> **Canonical Identifiers**: Plugin Name: **Parley** (Obsidian plugin ID: `parley`) · Single-file .NET CLI & Daemon: **`parley`** · OS AppData namespace: **`Parley`** (`parley` on Linux XDG) · Environment prefix: **`PARLEY_*`** · Vault Agent Skill: **`parley`**.

## 1. Problem Statement

Obsidian vaults hold prose notes (`.md`), architecture diagrams (`.excalidraw.md` / `.excalidraw`), and visual assets (`.png`, `.jpg`, `.webp`, `.svg`), while modern engineering review and iteration increasingly happen in interactive terminal coding agents (`omp`, `pi`, `copilot`, `claude`, `codex`). Existing Obsidian comment and AI plugins break down across four axes:

1. **Vault pollution**: Inline HTML comments (`<!-- ... -->`), callouts, or adjacent sidecar files dirty `git status`, corrupt Markdown previews, and clutter Obsidian's file explorer and backlink graph.
2. **Text-only anchoring**: Standard editor plugins only attach comments to Markdown character offsets, leaving Excalidraw scene elements and image regions unaddressable.
3. **Locked-in SDK execution**: Embedding a single LLM provider SDK inside Electron prevents users from running their own authenticated, tool-equipped CLI agents in a real shell environment.
4. **Fragile plugin lifecycle**: Hosting child processes directly inside Obsidian's renderer process kills active agent turns whenever the user reloads plugins, switches workspaces, or restarts the UI.

**Parley** solves this by pairing a **thin Obsidian UI + editor integration layer** with an **out-of-process, single-file .NET 11 daemon and PTY host (`parley`)**. Users annotate any vault artifact, dispatch review batches to any interactive CLI agent running in an integrated terminal tab, and review structured replies and diff suggestions live in place.

---

## 2. Core Invariants

1. **Zero Vault Pollution & Zero Implicit Mutation (v1)**:
   - Vault files (`.md`, `.excalidraw.md`, images) are **never** modified to embed comment markers, anchor IDs, or discussion threads.
   - By default, `.threads.json` sidecars live in a hidden `<vault>/.parley/threads/` folder (VaultHiddenFolder mode), invisible to Obsidian's file explorer, link indexer, and search index; per-vault `StorageMode` can move them to external OS app-data or beside the notes. Git users track or ignore `.parley/` per vault.
   - Vault files are mutated **only** when the user explicitly clicks **Accept** on a proposed diff suggestion (or intentionally asks an agent to perform direct file edits outside the review workflow).
2. **Arbitrary CLI Agent Support in Real PTYs**:
   - Agents run inside native OS pseudo-terminals (Windows ConPTY / Unix POSIX PTY) managed by the .NET daemon, rendered in Obsidian via `@xterm/xterm`. Any interactive TUI/CLI (`omp`, `pi`, `copilot`, `claude`, `codex`, custom scripts) works unmodified with full ANSI, bracketed paste, and tool access.
3. **Multi-Modal Polymorphic Targets**:
   - Every thread binds to its target through a discriminated-union `anchor` (`kind`: `"markdown_text"` | `"excalidraw_elements"` | `"image_region"` | `"file"`), supporting resilient text quote re-anchoring, Excalidraw element IDs with bounding-box fallback, resolution-independent normalized `[0..1]` image coordinates, and whole-file notes.
4. **Orca-Style Two-Way Batch Handoff (v1)**:
   - Users author `1..N` draft comments or replies across multiple vault files, then click **Send to Agent**.
   - The daemon transitions those items to `pending_agent`, writes a batch manifest, and injects a compact structured prompt into the selected PTY session.
   - Equipped with an Agent Skill, the CLI agent inspects the batch (`parley batch get <id>`) and posts replies, diff suggestions, and resolutions back through `parley` over loopback HTTP—updating Obsidian overlays in real time via WebSocket without touching vault files.
5. **Process Isolation Across UI Reloads**:
   - The `.NET 11` daemon runs independently of Electron's renderer lifecycle. Reloading **Parley** reconnects to the existing daemon and replays terminal scrollback buffers without interrupting running agent turns.

---

## 3. High-Level Component Topology

```mermaid
flowchart LR
    subgraph Vault["Obsidian Vault (Read-Only to Comments)"]
        MD[".md Notes"]
        EX[".excalidraw(.md)"]
        IMG["Images (.png/.svg/.webp)"]
    end

    subgraph Plugin["Thin Obsidian Plugin (Electron Renderer)"]
        direction TB
        CM6["CodeMirror 6 Decorations\n(Text Highlights & Diff Cards)"]
        EXA["Excalidraw Overlay\n(ExcalidrawAutomate Pins)"]
        IMO["Image Region Overlay\n(Normalized [0..1] Pins/Boxes)"]
        UI["React 19 Sidebar & Thread UI\n(zustand State Store)"]
        XTERM["Terminal View\n(@xterm/xterm + WebGL)"]
    end

    subgraph Backend["Thick .NET 11 Single-File Executable (parley)"]
        direction TB
        KESTREL["Kestrel Loopback Server\n(127.0.0.1 HTTP + WebSocket)"]
        STORE["ICommentStore & Anchor Engine\n(System.Text.Json + DiffPlex)"]
        BUS["In-Memory Event Bus\n(Thread & Batch Broadcasts)"]
        PTY["Cross-Platform PTY Host\n(ConPTY / forkpty + Ring Buffer)"]
        MCP["Optional MCP Server\n(parley mcp over stdio)"]
    end

    subgraph Storage["Thread Storage (Zero Vault Pollution)"]
        SIDECAR[".threads.json Sidecars\n(<vault>/.parley/threads/...)"]
        LOCK["runtime.json\n(PID, Port, Bearer Token)"]
    end

    subgraph Agent["Interactive CLI Agent Process"]
        TUI["omp / pi / copilot / claude / codex"]
        SKILL["Agent Skill (parley)\n(Invokes parley verbs)"]
    end

    MD -. "Read & Explicit Accept Patch" .-> CM6
    EX -. "Scene Element Lookup" .-> EXA
    IMG -. "Viewport Geometry" .-> IMO

    UI <-->|"REST + JSON WS\n(Bearer Auth)"| KESTREL
    XTERM <-->|"Binary WS\n(0x00 Data / 0x01 Control)"| KESTREL
    Plugin -. "Reads Discovery Lockfile\n& Lazy-Spawns Daemon" .-> LOCK

    KESTREL <--> STORE
    KESTREL <--> BUS
    KESTREL <--> PTY
    STORE <-->|"Atomic Temp+Rename"| SIDECAR
    STORE -. "Reads Vault Files\nfor Drift / Context" .-> Vault

    PTY <-->|"Pseudo-Terminal\nstdin / stdout"| TUI
    TUI --> SKILL
    SKILL -->|"Loopback HTTP\n(parley batch/thread)"| KESTREL
    TUI -. "Optional Tool Transport" .-> MCP
```

### Architectural Boundary Rationale

| Responsibility | Owner | Rationale |
| :--- | :--- | :--- |
| Editor decorations, viewport pin geometry, React thread cards, xterm canvas | **Obsidian Plugin (TS)** | Must run in Obsidian's DOM and bind directly to host-provided CodeMirror 6 instances and workspace leaves. |
| Sidecar persistence, atomic file writes, schema validation, vault ID mapping | **.NET 11 Daemon (`parley`)** | Single writer eliminates race conditions between Obsidian UI edits and concurrent CLI agent replies. |
| Fuzzy text re-anchoring, line/word diffing, suggestion patch verification | **.NET 11 Daemon (`parley`)** | `DiffPlex` in compiled C# keeps fuzzy matching and diff computation off the Electron UI thread. |
| PTY process spawning, ConPTY/POSIX lifecycle, scrollback ring buffering | **.NET 11 Daemon (`parley`)** | Avoids native Node C++ addon (`node-pty`) Electron ABI mismatches across Obsidian updates and survives plugin reloads. |
| Agent tool execution (`batch get`, `thread reply`, `thread suggest`, `thread resolve`, `mcp`) | **.NET 11 CLI (`parley`)** | Same self-contained binary acts as both background daemon and sub-15ms CLI client invoked by agents inside the PTY. Thread resolution is authorship-gated: an agent may only resolve threads it created; user-created threads are resolved from the Obsidian UI. |

---

## 4. Technology Stack

### Backend / Daemon / CLI / MCP (`src/daemon`)
- **Runtime**: C# / .NET 11 (`net11.0`). Release packages use self-contained single-file binaries for `win-x64` and `linux-x64`.
- **Transport**: ASP.NET Core Kestrel bound strictly to `127.0.0.1:0` (ephemeral port) with per-instance random bearer token persisted to `runtime.json`.
- **Serialization**: `System.Text.Json` source-generated serialization contexts (`JsonSerializerContext`) with explicit `[JsonPropertyName]` on every wire and storage DTO. No reflection conventions or implicit casing assumptions.
- **Diff & Anchoring**: `DiffPlex` for line/word diff generation and fuzzy `TextQuoteSelector` recovery when vault notes are edited externally.
- **PTY Interop**: Zero third-party native wrappers—direct P/Invoke to Windows ConPTY (`CreatePseudoConsole`, `ResizePseudoConsole`, `ClosePseudoConsole`) and POSIX `libc`/`libutil` (`forkpty` / `openpty`, `ioctl(TIOCSWINSZ)`).
- **MCP**: Official `ModelContextProtocol` C# SDK exposing the same domain operations over `stdio` when invoked via `parley mcp`.

### Frontend Obsidian Plugin (`src/plugin`)
- **Language & UI**: TypeScript (strict), React 19, `zustand` for client state synchronized with daemon WebSocket events.
- **Editor & Canvas Integration**:
  - `@codemirror/state` and `@codemirror/view` marked `external` in `esbuild` so Obsidian's host CM6 singletons are shared cleanly.
  - The CLI and MCP support Excalidraw element IDs. Native selection in the Excalidraw editor is a design target.
  - The image overlay anchors rectangles to normalized coordinates in standalone raster images.
- **Terminal**: `@xterm/xterm`, `@xterm/addon-fit`, and `@xterm/addon-webgl` attached to binary WebSocket streams from the daemon.
- **Bundling**: `esbuild` producing `main.js` and `styles.css` targeting Obsidian Desktop (`isDesktopOnly: true` in `manifest.json`).

---

## 5. Repository Layout

```text
parley/
├── docs/
│   ├── 00-overview.md                     # System invariants, topology, tech stack
│   ├── 01-storage-and-anchoring.md        # Sidecar JSON schema, ICommentStore, polymorphic anchors
│   ├── 02-daemon-and-pty-host.md          # Single-binary modes, Kestrel lockfile, ConPTY/Unix PTY, WS bus
│   └── 03-handoff-and-agent-protocol.md   # Batch state machine, PTY prompt injection, CLI verbs, skills & MCP
├── src/
│   ├── daemon/                            # .NET 11 solution & projects
│   │   ├── Cli/                           # Entrypoint: `serve`, CLI verbs, `mcp` command routing
│   │   ├── Core/                          # Domain models, ICommentStore, DiffPlex anchoring, batch engine
│   │   ├── Pty/                           # ConPTY (Windows) & POSIX PTY (macOS/Linux) + ring buffer
│   │   └── Server/                        # Kestrel loopback REST endpoints, JSON event WS, binary PTY WS
│   └── plugin/                            # Obsidian Desktop plugin (TypeScript + React 19)
│       ├── src/
│       │   ├── daemon/                    # Lockfile reader, process launcher, REST/WS client
│       │   ├── anchors/                   # CM6 StateField/ViewPlugin, Excalidraw & image overlays
│       │   ├── ui/                        # Sidebar review panel, inline popover cards, diff Accept/Reject
│       │   └── terminal/                  # xterm.js workspace ItemView & tab manager
│       ├── esbuild.config.mjs
│       └── manifest.json
└── tests/
    ├── Daemon.UnitTests/                  # Anchor drift/re-attach, DiffPlex suggestions, JSON schema roundtrips
    ├── Daemon.IntegrationTests/           # Loopback REST/WS auth, PTY spawn/resize/replay, CLI verb e2e
    └── Plugin.UnitTests/                  # Zustand reducers, coordinate normalization, CM6 range mapping
```

---

## 6. Architecture Specification Index

| Document | Scope |
| :--- | :--- |
| **[`01-storage-and-anchoring.md`](./01-storage-and-anchoring.md)** | `ICommentStore` storage roots (external app-data vs hidden `.obsidian` vs future in-vault), `.threads.json` `schema_version: 1` contract, atomic write semantics, polymorphic anchor union (`markdown_text`, `excalidraw_elements`, `image_region`, `file`), drift detection, and explicit diff application. |
| **[`02-daemon-and-pty-host.md`](./02-daemon-and-pty-host.md)** | `parley` single-binary execution modes (`serve`, CLI verbs, `mcp`), `runtime.json` discovery and bearer authentication, lazy startup & orphan lifecycle, Windows ConPTY / POSIX PTY implementation, scrollback ring buffer, and REST + WebSocket wire protocols. |
| **[`03-handoff-and-agent-protocol.md`](./03-handoff-and-agent-protocol.md)** | Orca-style batch review lifecycle (`draft` -> `pending_agent` -> replied/suggested/resolved), PTY bracketed-paste handoff formatting, `parley` command surface, auto-installed vault Agent Skill (`<vault>/.agents/skills/parley/`), and optional MCP parity. |

---

## 7. Canonical Naming & Identifiers

| Artifact | Value |
| :--- | :--- |
| **Obsidian Plugin Name / ID** | `Parley` / `parley` |
| **.NET Solution & Root Namespace** | `Parley.slnx` / `Parley.*` (`Parley.Cli`, `Parley.Core`, `Parley.Pty`, `Parley.Server`) |
| **Single-File Binary** | `parley` (`parley.exe` on Windows) |
| **Daemon State Root** | Default (plugin-launched): `<vault>/.parley/daemon/`; manual `parley serve` fallback: `%LOCALAPPDATA%\Parley` (Win) · `~/Library/Application Support/Parley` (macOS) · `${XDG_DATA_HOME:-~/.local/share}/parley` (Linux); override: `PARLEY_APPDATA_DIR` / `--app-data` |
| **Environment Variable Prefix** | `PARLEY_*` (`PARLEY_DAEMON_URL`, `PARLEY_DAEMON_TOKEN`, `PARLEY_VAULT_ID`, `PARLEY_VAULT_ROOT`, `PARLEY_PTY_SESSION_ID`, `PARLEY_APPDATA_DIR`) |
| **Vault Agent Skill Name** | `parley` (`<vault>/.agents/skills/parley/SKILL.md`) |
