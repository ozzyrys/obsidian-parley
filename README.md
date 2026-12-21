<img src="media/parley.svg" alt="" width="56">

# Parley

Review notes and images with AI agents inside Obsidian. Keep discussion in sidecar files rather than adding comment markup to your notes.

[![Parley demo in Obsidian](media/showcase.gif)](media/showcase.mp4)

[Watch the full-resolution silent demo](media/showcase.mp4) · [Amber Paper theme](extras/obsidian-theme/Amber%20Paper)

## Install

Packages target **Obsidian Desktop 1.8.0+** on **Windows x64** and **Linux x64**. There are no macOS, mobile, or ARM packages; macOS is unverified.

### Quick install (vault-local)

Run from inside your vault folder (or pass `-Vault <path>` / `--vault <path>`):

- **Windows (PowerShell):**
  ```powershell
  irm https://github.com/ozzyrys/obsidian-parley/releases/latest/download/install.ps1 | iex
  ```
- **Linux:**
  ```sh
  curl -fsSL https://github.com/ozzyrys/obsidian-parley/releases/latest/download/install.sh | sh
  ```

Both scripts download the latest GitHub Release, verify `SHA256SUMS`, and install into `<vault>/.obsidian/plugins/parley/` without touching `PATH` or existing plugin settings. To install the daemon globally instead (shared across vaults), pass `-Global` (optional `-AddToPath`) on Windows or `--global` on Linux.
### Manual install

1. Download `parley-win-x64.zip` or `parley-linux-x64.tar.gz` and `SHA256SUMS` from [Releases](https://github.com/ozzyrys/obsidian-parley/releases) (or from a [Release packages workflow run](https://github.com/ozzyrys/obsidian-parley/actions/workflows/release.yml) for pre-release builds).
2. Compare the archive's SHA-256 with its entry in `SHA256SUMS` (`Get-FileHash` in PowerShell, or `sha256sum -c SHA256SUMS --ignore-missing` on Linux).
3. Extract the `parley` folder into `<vault>/.obsidian/plugins/` and enable Parley in **Settings → Community plugins**. The self-contained daemon does not require a separate .NET runtime. Install and configure any agent CLI separately.
To build locally, use the toolchain in [CONTRIBUTING.md](CONTRIBUTING.md), run `npm --prefix src/plugin ci`, then run `pwsh -NoProfile -File publish.ps1 -SelfContained` on Windows or append `-Runtime linux-x64` on Linux. The installable folder is `dist/parley/`.

## Features

### Text threads

Select a sentence and discuss it inline. The note itself stays untouched — threads live in sidecar files.

![Text thread open in a note](media/feature-text-thread.png)

### Image threads

Ctrl-drag a rectangle on an image to anchor a thread to that region. The original image is never modified.

![Thread anchored to an image region](media/image-review.png)

### Inline diffs

Agents propose Markdown edits as inline diffs. Accept or reject each change right where it applies.

![Inline diff with Accept and Reject](media/feature-inline-diff.png)

### Built-in terminals

Run agent CLIs — Codex, Pi, OMP, agy, Claude Code, Copilot — in Obsidian terminals backed by a separate daemon. Sessions survive plugin reloads.

![Agent terminal in the right pane](media/feature-terminal.png)

### Tags and search

Tag threads and find them fast with search and `#tag` filters in the Threads panel.

![Searching threads with tags visible](media/feature-tags-search.png)

### Resolved history

Finished threads move into a collapsed Resolved section, keeping the open list focused without losing the record.

![Resolved threads expanded in the Threads panel](media/feature-resolved.png)

## Privacy and vault changes

The daemon listens on loopback. By default, threads are stored under `<vault>/.parley/threads/`; vault sync, backup, or version control can copy them. Keep `.parley/daemon/` private: it contains daemon state, including the local access token. Review batches can expose note excerpts, discussion history, and file paths to your chosen agent. The agent may have broader vault access and may send data to its provider.

Registering a vault installs `.agents/skills/parley/SKILL.md` if missing and updates version-stamped Parley skills. Automatic registration leaves unmarked files alone. A manual install can replace them. Accepting a proposed edit changes the note.

## MCP mode

Point your MCP client to the bundled `parley` executable over stdio:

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

- Use `<vault>/.obsidian/plugins/parley/parley.exe` on Windows or `<vault>/.obsidian/plugins/parley/parley` on Linux.
- `--vault` accepts a vault ID or path; you can omit it when the client starts in the vault or sets `PARLEY_VAULT_ID` or `PARLEY_VAULT_ROOT`.
- Select **External Watcher / MCP (no terminal)** in Obsidian when dispatching a batch to an external client.

[Contributing](CONTRIBUTING.md) · [Security](SECURITY.md) · [Changelog](CHANGELOG.md) · [MIT License](LICENSE)
