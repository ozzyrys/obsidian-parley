# 01 — Storage and Anchoring

Related documents:
- [00 — Overview](./00-overview.md)
- [02 — Daemon and PTY Host](./02-daemon-and-pty-host.md)
- [03 — Handoff and Agent Protocol](./03-handoff-and-agent-protocol.md)

---

## 1. Core Storage Invariants

1. **Zero Vault Mutation from Comments**: Adding, replying to, resolving, or re-anchoring threads NEVER modifies `.md`, `.excalidraw.md`, or image files in the vault. A vault file is modified only when the user explicitly clicks **Accept** on a pending edit suggestion.
2. **Vault-local Sidecar Storage (v1 default)**: By default, `.threads.json` sidecar files live in a hidden `<vault>/.parley/threads/` folder inside the vault directory (user decision 2026-11-13). They are invisible to Obsidian's file explorer, quick switcher, backlink graph, and search index; `git status` shows the `.parley/` folder (track or ignore per vault).
3. **Format Portability**: Switching storage locations moves `.threads.json` files verbatim without altering schema or IDs.

---

## 2. Storage Location Strategy (`ICommentStore` & `StorageMode`)

Persistence is abstracted behind `ICommentStore`, configured per vault via `StorageMode`:

| `StorageMode` | Phase | Root Path Pattern | Git / Sync Visibility | Primary Use Case |
| :--- | :--- | :--- | :--- | :--- |
| `ExternalAppData` | Opt-in | `<AppDataRoot>/vaults/<vault-id>/threads/<relpath>.threads.json` | Outside vault; zero `git status` noise | Keeping the vault tree completely untouched (incl. no hidden dir) |
| `VaultHiddenFolder` | **v1 (Default)** | `<vault-root>/.parley/threads/<relpath>.threads.json` | Inside vault hidden dir; git-trackable | Default: threads travel with the vault across machines via Git/sync |
| `AdjacentSidecar` | Phase 2 (Opt-in) | `<vault-root>/<relpath>.threads.json` | Beside source notes; visible to Git | Explicit co-located archival alongside documents |

### Platform Paths for `ExternalAppData`

`<AppDataRoot>` resolves via `Environment.SpecialFolder.LocalApplicationData` / XDG conventions:
- **Windows**: `%LOCALAPPDATA%\Parley\vaults\<vault-id>\threads\<relpath>.threads.json`
- **macOS**: `~/Library/Application Support/Parley/vaults/<vault-id>/threads/<relpath>.threads.json`
- **Linux**: `${XDG_DATA_HOME:-~/.local/share}/parley/vaults/<vault-id>/threads/<relpath>.threads.json`

For plugin-launched daemons `<AppDataRoot>` is `<vault>/.parley/daemon` (vault-scoped — see 02 §2.1); the OS paths above are the manual-`serve` / explicit-override fallbacks.

`<relpath>` mirrors the vault-relative POSIX path normalized to Unicode NFC (for example, `architecture/api-design.md` maps to `threads/architecture/api-design.md.threads.json`). Path resolution rejects `..` segments, rooted paths, and alternate data streams before touching disk.

### `vault-id` Resolution and Registry

`<AppDataRoot>/vaults/registry.json` maps deterministic vault identifiers to canonical filesystem roots:

```json
{
  "schema_version": 1,
  "vaults": [
    {
      "vault_id": "v_8f3a91c2e4b0d5f6",
      "obsidian_app_id": "4d92b71c8a0f1234",
      "canonical_path": "C:/Users/me/Documents/EngineeringVault",
      "storage_mode": "vault_hidden_folder",
      "updated_at_utc": "2026-11-11T09:30:00Z"
    }
  ]
}
```

- When Obsidian boots the plugin, it passes both the canonical vault root path and Obsidian's internal vault identifier (`app.appId`).
- If the user moves or renames the vault folder on disk, matching `obsidian_app_id` updates `canonical_path` in `registry.json` automatically without orphaning external `.threads.json` files.
- When invoked standalone from the CLI outside Obsidian, the daemon resolves `vault_id` by walking parent directories from `cwd` to match `canonical_path`.

### Rename and Move Tracking

1. **In-Obsidian Rename/Move (Primary)**:
   - The plugin subscribes to `app.vault.on('rename', (file, oldPath) => ...)`.
   - On rename or folder move, the plugin calls `POST /v1/vaults/{vault_id}/files/rename` with `{ "old_path": "drafts/spec.md", "new_path": "specs/auth.md" }`.
   - For directory renames, Obsidian fires `rename` per child `TFile` or the daemon relocates the matching subtree prefix atomically, updates `file_path` inside each `.threads.json`, updates in-memory indexes, and broadcasts `file.renamed` over WebSocket.
2. **Out-of-Band Rename (`git mv` / Explorer)**:
   - `FileSystemWatcher` observes `Renamed` events directly when performed as an OS rename within the vault.
   - If `git checkout` or an external tool performs delete + create, the daemon matches the new file's SHA-256 (`file_sha256`) against recently deleted files within a short reconciliation window (5 seconds) and migrates the sidecar automatically.

### Atomic Writes and Concurrency

Every mutation to a `.threads.json` file runs behind a per-file `SemaphoreSlim(1, 1)` inside the daemon:
1. Serialize UTF-8 JSON (no BOM, deterministic field order) to `<target>.tmp.<pid>.<ulid>` in the same directory.
2. Flush kernel buffers via `RandomAccess.FlushToDisk(handle)`.
3. Atomically replace the destination via `File.Move(tempPath, targetPath, overwrite: true)`.
4. Delete leftover `.tmp.*` files older than 5 minutes on daemon startup.

### `FileSystemWatcher` Loops

The daemon runs two `FileSystemWatcher` pipelines with 150 ms per-path debounce:
- **Vault Watcher** (`<vault-root>`, excluding `.git/` and `node_modules/`): Detects external edits to `.md`, `.excalidraw.md`, and image files (e.g., `git pull` or agent edits). Triggers background anchor re-resolution against the new file contents; if any anchor offsets or statuses change, persists updated hints and broadcasts `threads.reanchored`.
- **Thread Store Watcher** (active `threads/` directory): Detects external sidecar updates (primarily relevant in `VaultHiddenFolder` or `AdjacentSidecar` modes during `git pull`). Self-writes are ignored by tracking `(file_path, last_write_sha256)` in memory before `File.Move`.

---

## 3. Sidecar Schema (`.threads.json` v1)

All JSON contracts use `System.Text.Json` source generation (`JsonSerializerContext`) with explicit `[JsonPropertyName]` in `snake_case`. Relying on runtime reflection or implicit naming policies is prohibited.

### Complete Example

```json
{
  "schema_version": 1,
  "file_path": "specs/distributed-lock.md",
  "file_sha256": "9f86d081884c7d659a2feaa0c55ad015a3bf4f1b2b0b822cd15d6c15b0f00a08",
  "updated_at": "2026-11-11T14:22:10.412Z",
  "threads": [
    {
      "id": "thr_01jcda8k9w4x7v2m5n8p1q3r6s",
      "status": "open",
      "pending_state": "idle",
      "active_batch_id": null,
      "created_at": "2026-11-11T14:18:02.100Z",
      "updated_at": "2026-11-11T14:22:10.412Z",
      "resolved_at": null,
      "anchor": {
        "kind": "markdown_text",
        "status": "attached",
        "exact": "The lease expires after 30 seconds without heartbeat.",
        "current_text": "The lease expires after 30 seconds without heartbeat.",
        "prefix": "## Lease Renewal\n\nClients renew every 10s. ",
        "suffix": " If clock skew exceeds 5s, fencing tokens reject",
        "start_line": 42,
        "end_line": 42,
        "start_offset": 1184,
        "end_offset": 1237
      },
      "messages": [
        {
          "id": "msg_01jcda8ka09z2x4c6v8b0n2m4q",
          "role": "user",
          "author_name": "me",
          "body": "Is 30s too aggressive when GC pauses coincide with region failover? Propose tighter fencing wording.",
          "delivery_state": "sent",
          "batch_id": "bat_01jcda9r2t5y8u1i3o5p7a9s1d",
          "created_at": "2026-11-11T14:18:02.100Z"
        },
        {
          "id": "msg_01jcdab1m4k8j2h6g0f4d8s2a6",
          "role": "agent",
          "author_name": "omp",
          "body": "30s with a 10s heartbeat gives 3 missed beats, which is standard, but you should state monotonic local deadline tracking explicitly so GC pauses on the client force self-demotion before lease expiry.",
          "delivery_state": "delivered",
          "batch_id": "bat_01jcda9r2t5y8u1i3o5p7a9s1d",
          "created_at": "2026-11-11T14:22:10.412Z"
        }
      ],
      "suggestion": {
        "id": "sug_01jcdab1n0p9o8i7u6y5t4r3e2",
        "source_message_id": "msg_01jcdab1m4k8j2h6g0f4d8s2a6",
        "old_text": "The lease expires after 30 seconds without heartbeat.",
        "replacement_text": "The lease expires after 30 seconds without heartbeat; clients MUST track expiry against a monotonic clock and abort writes locally after 25 seconds without renewal.",
        "status": "pending",
        "created_at": "2026-11-11T14:22:10.412Z",
        "resolved_at": null
      }
    }
  ]
}
```

### C# Serialization Contract Summary

```csharp
[JsonPolymorphic(TypeDiscriminatorPropertyName = "kind")]
[JsonDerivedType(typeof(MarkdownTextAnchor), "markdown_text")]
[JsonDerivedType(typeof(ExcalidrawElementsAnchor), "excalidraw_elements")]
[JsonDerivedType(typeof(ImageRegionAnchor), "image_region")]
[JsonDerivedType(typeof(FileAnchor), "file")]
public abstract record ThreadAnchor
{
    [JsonPropertyName("status")]
    public required AnchorStatus Status { get; init; } // attached | drifted | orphaned
}
```

| Field | Values | Semantics |
| :--- | :--- | :--- |
| `threads[].status` | `"open"` \| `"resolved"` | Resolved threads collapse from default editor gutters unless "Show Resolved" is toggled. |
| `threads[].pending_state` | `"draft"` \| `"pending_agent"` \| `"idle"` | `"draft"` = queued locally for next batch; `"pending_agent"` = dispatched to PTY agent, awaiting CLI reply; `"idle"` = caught up. |
| `messages[].role` | `"user"` \| `"agent"` | Author classification used for UI styling, unread badges, and batch staging filters. |
| `suggestion.status` | `"pending"` \| `"accepted"` \| `"rejected"` | Only one `"pending"` suggestion may exist per thread at a time; a newer agent suggestion supersedes an unreviewed pending suggestion. |

---

## 4. Polymorphic Anchor Model (`anchor.kind`)

### Offset Normalization Rule

Both JavaScript/CodeMirror 6 (`EditorState.doc`) and .NET (`string` / `ReadOnlySpan<char>`) index text by **UTF-16 code units**. Before computing `start_offset`, `end_offset`, `start_line`, and `end_line`, line endings are normalized to `\n` (LF) in memory (mirroring CodeMirror 6's internal document model). Surrogate pairs (emoji, astral CJK) therefore advance offsets identically in both TypeScript and C# with zero conversion drift. `start_line` and `end_line` are 1-based inclusive.

---

### 4.1 `markdown_text` Anchor

Follows the W3C Web Annotation `TextQuoteSelector` + `TextPositionSelector` pattern.

- `exact`: Original selected text when the thread was anchored (or last re-anchored).
- `current_text`: The matched slice currently present in the document (identical to `exact` when `attached`; mutated text when `drifted`).
- `prefix`: Up to 48 UTF-16 code units immediately preceding the selection.
- `suffix`: Up to 48 UTF-16 code units immediately following the selection.
- `start_offset` / `end_offset` / `start_line` / `end_line`: Fast-path positional hints.

#### 3-Tier Resolution Cascade (C#)

```mermaid
flowchart TD
    A[Load LF-normalized document text] --> T1{Tier 1: Slice at start_offset..end_offset<br/>matches current_text or exact?}
    T1 -- Yes --> S1[Status = attached<br/>Keep offsets]
    T1 -- No --> T2{Tier 2: Exact substring search<br/>for current_text, then exact}
    T2 -- 1 match --> S2[Status = attached<br/>Update offsets & line hints]
    T2 -- K > 1 matches --> T2D[Score prefix + suffix overlap<br/>Tie-break by min abs offset delta]
    T2D --> S2
    T2 -- 0 matches --> T3[Tier 3: DiffPlex + windowed fuzzy match]
    T3 --> T3C{Composite score >= 0.72?}
    T3C -- Yes --> S3[Status = drifted<br/>Update offsets & current_text<br/>Preserve original exact]
    T3C -- No --> S4[Status = orphaned<br/>Retain last start_line / start_offset hint]
```

1. **Tier 1 — Exact Offset Verify (`O(1)`)**:
   - Bounds-check `end_offset <= doc.Length` and compare `doc.AsSpan(start_offset, len)` ordinal against `current_text` (or `exact`).
   - Handles 99% of loads when edits occurred below the anchor or file did not change.
2. **Tier 2 — Exact Quote + Context Disambiguation (`O(N)`)**:
   - Search all ordinal occurrences of `current_text` (falling back to `exact`).
   - Single hit: update `start_offset`, `end_offset`, `start_line`, `end_line`; set `status = "attached"`.
   - Multiple hits (e.g., repeated bullet `TODO` or parameter name): score each candidate $i$ using normalized longest-common-suffix on `prefix` ($w = 0.45$), longest-common-prefix on `suffix` ($w = 0.45$), and inverse distance decay from `start_offset` ($w = 0.10$). Highest score wins.
3. **Tier 3 — Fuzzy Match (`DiffPlex` + Bounded Edit Distance)**:
   - Narrow search window around `start_offset ± 4096` chars first, expanding to full document only if local window yields `< 0.72`.
   - Anchor surrounding `prefix` and `suffix` via `DiffPlex` (`Differ.CreateCharacterDiffs` / `CreateWordDiffs`) to bracket the mutated region when the user rewrote words inside the highlighted sentence, refined with Myers/Bitap edit similarity against `exact`.
   - If composite similarity $\ge 0.72$: bind to the mutated span, set `current_text` to the new slice, keep `exact` untouched as historical reference, and set `status = "drifted"` (rendered with a dashed amber underline in CM6).
   - If $< 0.72$: set `status = "orphaned"`. The thread remains visible in the sidebar under an "Orphaned" badge at its last known `start_line` sort position.
4. **Manual Recovery ("Re-anchor to selection")**:
   - Any `drifted` or `orphaned` thread card exposes **Re-anchor to current selection** in Obsidian.
   - Calls `POST /v1/vaults/{vault_id}/threads/{id}/reanchor` with the new editor selection, overwriting `exact`, `current_text`, `prefix`, `suffix`, and offsets, and restoring `status = "attached"`.

---

### 4.2 `excalidraw_elements` Anchor

```json
{
  "kind": "excalidraw_elements",
  "status": "attached",
  "element_ids": ["el_9x82ka1", "el_4m10pz9"],
  "fallback_bounds": { "x": 420.5, "y": -180.0, "w": 310.0, "h": 145.0 },
  "text_preview": "API Gateway -> Auth Service"
}
```

- **Frontend Integration**: Hooks `obsidian-excalidraw-plugin` (`app.plugins.getPlugin("obsidian-excalidraw-plugin")` / `ExcalidrawAutomate`) when an Excalidraw view is active. Selecting 1..N shapes/arrows/text nodes exposes a floating "Add Comment" action and renders numbered pin badges transformed via the active viewport `{ scrollX, scrollY, zoom }`.
- **Daemon Scene Parsing**: Supports both raw `.excalidraw` JSON and `.excalidraw.md` hybrid notes (`## Drawing` fenced block — raw JSON or `compressed-json` LZ-String Base64 — plus `## Text Elements` lookup).
- **Resolution Rules**:
  - All `element_ids` present with `isDeleted == false`: recompute union axis-aligned bounding box `{ x, y, w, h }`, update `fallback_bounds`, `status = "attached"`.
  - Subset of `element_ids` remaining: compute bounds over surviving elements, `status = "drifted"`.
  - All `element_ids` missing or `isDeleted == true`: render ghost pin at cached `fallback_bounds`, `status = "orphaned"`.

---

### 4.3 `image_region` Anchor

```json
{
  "kind": "image_region",
  "status": "attached",
  "x": 0.245,
  "y": 0.612,
  "w": 0.180,
  "h": 0.095
}
```

- **Normalized Coordinates**: `x`, `y`, `w`, `h` are clamped to `[0.0, 1.0]` relative to the image's natural width and height (`naturalWidth` / `naturalHeight`, or SVG `viewBox`). Point pins store `w: 0, h: 0`.
- **Supported Surfaces**: Standalone Obsidian image tabs (`.png`, `.jpg`, `.jpeg`, `.webp`, `.svg`) and inline Markdown embeds (`![[diagram.png]]`). An absolute-positioned SVG/HTML overlay tracks `ResizeObserver` on the rendered `<img>` element so pins never shift across zoom levels, DPI changes, or split-pane resizes.
- **Vision Context for CLI Agents**: When an `image_region` thread is included in an agent handoff batch, the daemon generates two read-only temporary artifacts under `<AppDataRoot>/tmp/batches/<batch-id>/` (never inside the vault):
  1. `<thread-id>-annotated.png`: Full image downscaled to max `1568px` long edge with a high-contrast bounding box + thread label drawn at `(x, y, w, h)`.
  2. `<thread-id>-crop.png`: Padded `2x` context crop around the region for fine text/UI inspection.
  Paths to both temp images are returned by `parley batch get <batch-id>` so vision-capable CLI agents (`omp`, `claude`, `copilot`, `codex`) can read them directly.

---

### 4.4 `file` Anchor

```json
{
  "kind": "file",
  "status": "attached"
}
```

- Attaches a thread to the document as a whole ("page note") for any file type in the vault.
- Always resolves to `status = "attached"` as long as `file_path` exists. Rendered in the document top bar badge and pinned at the top of the sidebar thread list.

---

## 5. Suggested Edits Lifecycle

Edit suggestions apply to `markdown_text` threads (and text elements in `excalidraw_elements`). Source files remain untouched on disk until explicit user acceptance.

```mermaid
stateDiagram-v2
    [*] --> Pending : parley thread suggest
    Pending --> Accepted : User clicks Accept
    Pending --> Rejected : User clicks Reject
    Pending --> Superseded : Agent posts newer suggestion
    Accepted --> [*]
    Rejected --> [*]
    Superseded --> [*]
```

### 1. Creation & Diff Computation
- The agent invokes `parley thread suggest <thread-id> --replace "..."`.
- Daemon validates the thread anchor is `attached` or `drifted`, snapshots the target's `current_text` into `suggestion.old_text`, stores `replacement_text`, sets `suggestion.status = "pending"`, and computes word-level diff tokens via `DiffPlex` (`Differ` with custom word/whitespace/punctuation tokenizer).
- Daemon broadcasts `suggestion.added` over WebSocket with precomputed diff spans so the frontend avoids duplicate diffing logic.

### 2. Inline CM6 & Sidebar Rendering
- **CodeMirror 6 Overlay**: A CM6 `StateField` maps `[start_offset, end_offset]` through live document `ChangeDesc` transactions as the user types elsewhere in the buffer:
  - `Decoration.mark({ class: "cm-comment-suggest-del" })` styles `old_text` with subtle red strikethrough.
  - `Decoration.widget({ widget: InlineSuggestionWidget, side: 1 })` renders the green `replacement_text` preview inline (or block-level for multi-line replacements) with compact **Accept** / **Reject** buttons.
- **Sidebar Thread Card**: Displays the `DiffPlex` word diff alongside the agent's rationale message.

### 3. Accept Execution Path
- **File Open in Active Editor**: Obsidian applies the replacement via `EditorView.dispatch({ changes: { from, to, insert: replacement_text } })` after verifying `state.sliceDoc(from, to) === suggestion.old_text`. Applying through CM6 preserves full native Undo/Redo (`Ctrl+Z`) history and avoids dirty-buffer race conditions. Once applied, the plugin calls `POST /v1/vaults/{vault_id}/threads/{id}/suggestions/{suggestion_id}/decision` (`{"action":"accept"}`) to record `status = "accepted"`, update `exact = current_text = replacement_text`, and shift downstream thread offsets in the same file by $\Delta = \text{len}(\text{replacement}) - \text{len}(\text{old})$.
- **File Closed**: Daemon verifies on-disk slice at resolved anchor matches `suggestion.old_text` (re-running Tier 1/2 resolution first), patches the vault file atomically, recomputes `file_sha256` and sibling offsets, and marks `suggestion.status = "accepted"`. If the user edited the target text after the suggestion was created such that `old_text` no longer matches, Accept returns `409 Conflict` and prompts the user to copy or ask the agent to refresh the suggestion.

### 4. Reject Execution Path
- Calls `POST /v1/vaults/{vault_id}/threads/{id}/suggestions/{suggestion_id}/decision` (`{"action":"reject"}`).
- Updates `suggestion.status = "rejected"` and `resolved_at` in `.threads.json`, removes the inline CM6 diff widget, and never touches the vault file.
