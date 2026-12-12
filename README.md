# Parley

Obsidian Desktop plugin for reviewing Markdown notes with CLI AI agents. Leave anchored comments, send batches of drafts to a built-in agent terminal, and accept or reject inline edits without modifying your `.md` files.

> *[Placeholder: Hero screenshot or 30s clip — note with inline comment card, diff suggestion, and agent terminal tab.]*

## What it does

- **Clean Markdown comments**: Attach threads to selected text or whole files. Highlights and cards show in the editor and the **Parley Threads** sidebar (filterable by file, vault, and status), re-anchor as you edit, and never add markers to your `.md` files.
- **Batch review**: Draft comments across multiple notes, check the ones you want in the sidebar batch bar, and send them together—or dispatch a single thread immediately.
- **Inline edit suggestions**: Agents can reply in a thread or propose text replacements shown as inline diffs. Click **Accept** (preserves Undo) or **Reject**. Notes only change when you accept.
  > *[Placeholder: Screenshot or short clip of accepting an inline diff suggestion.]*
- **Built-in agent terminals**: Run `agy` (Antigravity CLI), `claude`, `codex`, `copilot`, `omp`, `pi`, your default shell, or custom CLI presets in Obsidian tabs. Installed agents are detected automatically; you can enable, disable, or pass custom flags to any command in settings (e.g. changing `omp` to `omp --continue`). Sessions run in the background, so plugin reloads do not kill active agents.
  > *[Placeholder: Screenshot of the Parley Terminal view.]*
- **External agent support**: Use the vault-scoped agent skill installed automatically by Parley, or connect external tools via `parley mcp` and `parley watch` using the **External Watcher / MCP (no terminal)** batch target.

## Requirements

- **Obsidian Desktop** `1.8.0+` (desktop only; no mobile support).
- **Windows** or **Linux**. **macOS builds have never been tested on real hardware** (no Mac available), so macOS support is unverified and provided as-is.
- Any CLI agent you want to use installed on your `PATH`.

## Installation

1. Download `main.js`, `manifest.json`, `styles.css`, and the `parley` binary (`parley.exe` on Windows) from the release.
2. Copy them into `<your-vault>/.obsidian/plugins/parley/`.
3. On Linux/macOS, run `chmod +x parley`.
4. Open **Settings → Community plugins**, reload the list if needed, and enable **Parley**.
5. **Agent skill**: Agents need the `parley` skill to read batches and post replies or suggestions instead of editing notes directly. Parley installs it automatically into `<your-vault>/.agents/skills/parley/SKILL.md` (check status, update, or remove it under **Settings → Parley → Vault Agent Skill**). If you want it globally or use a harness that reads a different folder (such as `.claude/skills/`), copy or symlink it manually.

If you keep `parley` elsewhere, set its location under **Settings → Parley → Daemon binary path**.

## Quick start

1. Highlight text in a note and run **Parley: Add comment on selection** to save a draft.
2. Open the **Parley Threads** sidebar from the ribbon or command palette.
3. Pick a running terminal, a new agent preset, or **External Watcher / MCP**, then send your batch.
4. Review replies and click **Accept** or **Reject** on proposed edits.

## MCP mode

If you use an MCP-compatible client outside Obsidian (such as Claude Desktop, Claude Code, Cursor, or Codex), point it to `parley mcp` over stdio while Obsidian is running:

```json
{
  "mcpServers": {
    "parley": {
      "command": "<path-to-parley>",
      "args": ["mcp", "--vault", "<path-to-your-vault>"]
    }
  }
}
```

`--vault` can be omitted if your client starts `parley` inside the vault folder. In Obsidian's batch bar, pick **External Watcher / MCP (no terminal)** to send batches to an MCP client.

Available tools and resources:

- **Threads & batches**: `get_review_batch`, `list_threads`, `get_thread`, `reply_thread`, `suggest_edit`, `create_thread`, and `resolve_thread` (agent-created threads only).
- **Interactive approval**: `ask_question` notifies you in Obsidian and waits for your reply; `request_review` submits suggestions and waits until you accept or reject each one.
- **Batch push**: `wait_for_batch` waits for the next dispatched batch, and `parley://vault/batches/latest` supports resource subscriptions.

## Data & settings

Comments are stored in `<your-vault>/.parley/threads/` (hidden from Obsidian's file explorer, search, and backlinks; commit or `.gitignore` as preferred). Under **Settings → Parley**, you can set the binary path, toggle auto-submit on batch paste, customize terminal presets, and manage the vault agent skill.
