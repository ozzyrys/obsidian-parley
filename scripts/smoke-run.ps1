# Automated end-to-end smoke: stage-free (expects scripts/smoke-stage.ps1 already run or a live root),
# launches isolated Obsidian, drives the plugin via CDP (trust click, daemon connect, thread create,
# WS store update, CM6 decoration, sidebar card, skills status, screenshot), then tears everything down.
# Usage: pwsh -NoLogo -NoProfile -File scripts/smoke-run.ps1 [-Root <dir>]
param(
  [string]$Root = "",
  [string]$ObsidianExe = "C:/Program Files/Obsidian/Obsidian.exe"
)
$ErrorActionPreference = "Stop"
$repoRoot = Split-Path $PSScriptRoot -Parent
if ([string]::IsNullOrWhiteSpace($Root)) { $Root = Join-Path $repoRoot ".tmp/obsidian-smoke" }

$env:PARLEY_APPDATA_DIR = "$root/daemon-data"
$env:PARLEY_SKILLS_HOME = "$root/skills-home"

$proc = Start-Process $ObsidianExe `
  -ArgumentList "--user-data-dir=`"$root/profile`"", "--remote-debugging-port=0" -PassThru
Write-Output "Obsidian PID: $($proc.Id)"

try {
  node (Join-Path $PSScriptRoot "smoke-cdp.mjs") $root
  $code = $LASTEXITCODE
} finally {
  # Teardown: Obsidian first, then the isolated daemon.
  if (-not $proc.HasExited) { Stop-Process -Id $proc.Id -Force -ErrorAction SilentlyContinue }
  Start-Sleep -Milliseconds 500
  $runtimePath = Join-Path $root "daemon-data/runtime.json"
  if (Test-Path $runtimePath) {
    try {
      $info = Get-Content $runtimePath -Raw | ConvertFrom-Json
      Stop-Process -Id $info.pid -Force -ErrorAction SilentlyContinue
    } catch { Write-Output "daemon pid lookup failed: $_" }
  }
  Get-Process parley -ErrorAction SilentlyContinue |
    Where-Object { $_.Path -like "$root\*" } |
    Stop-Process -Force -ErrorAction SilentlyContinue
}

exit $code
