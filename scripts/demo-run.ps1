# Launch (or clean up) the isolated Parley demo: Obsidian with a throwaway profile + vault,
# daemon data and skills home under the smoke root. NEVER touches the user's real Obsidian profile.
# Usage:
#   pwsh -NoLogo -NoProfile -File scripts/demo-run.ps1              # clean up previous, then launch (stays open)
#   pwsh -NoLogo -NoProfile -File scripts/demo-run.ps1 -NoLaunch    # clean up only
param(
  [switch]$NoLaunch,
  [string]$Root = "",
  [string]$ObsidianExe = "C:/Program Files/Obsidian/Obsidian.exe"
)
$ErrorActionPreference = "Stop"
$repoRoot = Split-Path $PSScriptRoot -Parent
if ([string]::IsNullOrWhiteSpace($Root)) { $Root = Join-Path $repoRoot ".tmp/obsidian-smoke" }

# Kill any leftover demo daemon/Obsidian from a previous manual session (demo profile only).
Get-CimInstance Win32_Process -Filter "Name = 'Obsidian.exe'" -ErrorAction SilentlyContinue |
  Where-Object { $_.CommandLine -like "*$root/profile*" } |
  ForEach-Object { Stop-Process -Id $_.ProcessId -Force -ErrorAction SilentlyContinue }
$runtimePath = Join-Path $root "daemon-data/runtime.json"
if (Test-Path $runtimePath) {
  try {
    $info = Get-Content $runtimePath -Raw | ConvertFrom-Json
    Stop-Process -Id $info.pid -Force -ErrorAction SilentlyContinue
  } catch { }
}
Start-Sleep -Milliseconds 500

if ($NoLaunch) {
  Write-Output "Cleaned up previous demo processes (no launch)."
  exit 0
}

$env:PARLEY_APPDATA_DIR = "$root/daemon-data"
$env:PARLEY_SKILLS_HOME = "$root/skills-home"

Start-Process $ObsidianExe `
  -ArgumentList "--user-data-dir=`"$root/profile`"", "--remote-debugging-port=0"
Write-Output "Demo Obsidian launched (profile: $root/profile). It stays open for manual testing."
Write-Output "Isolated daemon data: $root/daemon-data ; skills home: $root/skills-home"
