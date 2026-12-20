# Parley

Review Markdown notes and images with AI agents inside Obsidian. Discuss changes in place without adding comment markup to your files.

> *[Placeholder: Hero screenshot or 30s clip — note with inline comment card, diff suggestion, and agent terminal tab.]*

> *[Placeholder: Screenshot of an inline comment on a selected image region.]*

## Features

- **Inline threads.** Comment on selected text, whole notes, or a rectangle on an image. Click a highlight to reopen the discussion. Image reviews leave the original untouched.
- **Send or batch.** Send one thread, or save drafts across files and send them together. See recent terminal activity and unsend or retry pending threads.
- **Review edits.** Accept or reject proposed Markdown changes in an inline diff. Replies support tables and links to vault files.
  > *[Placeholder: Screenshot or short clip of accepting an inline diff suggestion.]*
- **Find threads.** Remembered sidebar filters, optional jump-to-anchor, and a separate resolved section.
- **Built-in terminals.** Run Claude Code, Codex, Copilot, or your own CLI in Obsidian. Sessions survive plugin reloads.
  > *[Placeholder: Screenshot of the Parley Terminal view.]*
- **MCP & external agents.** Choose **External Watcher / MCP** to send review batches to an MCP client or CLI watcher without opening an Obsidian terminal. Agents can reply, ask questions, and request approval on edits.

## Install

Obsidian Desktop 1.8.0+ on Windows or Linux; macOS unverified. Put the release files in `<vault>/.obsidian/plugins/parley/` and enable **Parley** in Community plugins.

## MCP mode

If you use an MCP-compatible client outside Obsidian (such as Claude Desktop, Claude Code, Cursor, or Codex), point it to `parley mcp` over stdio:

```json
{
  "mcpServers": {
    "parley": {
      "command": "<path-to-parley>",
      "args": ["mcp", "--vault", "<id-or-path>"]
    }
  }
}
```

- By default, `<path-to-parley>` is `<vault>/.obsidian/plugins/parley/parley.exe` on Windows (`parley` on Linux/macOS).
- `--vault` accepts a vault ID or path and can be omitted if your client starts `parley` inside the vault folder (or sets `PARLEY_VAULT_ID` / `PARLEY_VAULT_ROOT`).
- `parley mcp` connects to the running daemon automatically (or starts one if needed). In Obsidian's batch bar, choose **External Watcher / MCP (no terminal)** to send batches to an MCP client.

Available tools and resources:

- **Threads & batches**: `get_review_batch`, `list_threads`, `get_thread`, `reply_thread`, `suggest_edit`, `create_thread`, `tag_thread`, and `resolve_thread` (agent-created threads only).
- **Interactive approval**: `ask_question` notifies you in Obsidian and waits for your reply; `request_review` submits suggestions and waits until you accept or reject each one.
- **Batch push**: `wait_for_batch` waits for the next dispatched batch, and `parley://vault/batches/latest` (`application/json`) supports resource subscriptions.
