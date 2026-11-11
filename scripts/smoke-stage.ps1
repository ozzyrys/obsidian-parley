# Stage a fresh isolated Obsidian profile + vault for the Parley plugin (manual demo or CDP smoke).
# Usage: pwsh -NoLogo -NoProfile -File scripts/smoke-stage.ps1 [-Root <dir>]
param(
  [string]$Root = ""
)
$ErrorActionPreference = "Stop"
$repoRoot = Split-Path $PSScriptRoot -Parent
if ([string]::IsNullOrWhiteSpace($Root)) { $Root = Join-Path $repoRoot ".tmp/obsidian-smoke" }
if (Test-Path $root) { Remove-Item $root -Recurse -Force }
$vault = Join-Path $root "vault"
$profile = Join-Path $root "profile"
$pluginDir = Join-Path $vault ".obsidian/plugins/parley"
New-Item -ItemType Directory -Path $pluginDir, (Join-Path $vault "notes"), $profile, (Join-Path $root "daemon-data"), (Join-Path $root "skills-home") -Force | Out-Null

Copy-Item (Join-Path $repoRoot "src/plugin/main.js"), (Join-Path $repoRoot "src/plugin/styles.css"), (Join-Path $repoRoot "src/plugin/manifest.json") -Destination $pluginDir
Copy-Item (Join-Path $repoRoot "src/daemon/Parley.Cli/bin/Debug/net10.0/*") -Destination $pluginDir -Recurse
Set-Content (Join-Path $vault ".obsidian/community-plugins.json") '["parley"]'

$note = "# Hello Parley`n`nThis is a smoke note.`n`nSecond line of content.`n`nThird line for anchors.`n"
Set-Content (Join-Path $vault "notes/hello.md") $note -NoNewline

$key = [Convert]::ToHexString([Text.Encoding]::UTF8.GetBytes("smoketest"))
$obsidianJson = @{ vaults = @{ $key = @{ path = $vault; ts = [DateTimeOffset]::UtcNow.ToUnixTimeMilliseconds(); open = $true } } }
$obsidianJson | ConvertTo-Json -Depth 5 | Set-Content (Join-Path $profile "obsidian.json")
Write-Output "STAGED vault=$vault profile=$profile"
