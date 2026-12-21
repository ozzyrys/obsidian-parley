# Build and package the Parley Obsidian plugin + Release daemon into dist/parley
# ready to drop into <vault>/.obsidian/plugins/parley/.
#
# Usage:
#   pwsh -NoLogo -NoProfile -File publish.ps1
#   pwsh -NoLogo -NoProfile -File publish.ps1 -SelfContained
#   pwsh -NoLogo -NoProfile -File publish.ps1 -OutputDir "C:\path\to\vault\.obsidian\plugins\parley"
#   pwsh -NoLogo -NoProfile -File publish.ps1 -Runtime linux-x64 -SkipProbe
param(
  [string]$OutputDir = "",
  [string]$Runtime = "win-x64",
  [switch]$SelfContained,
  [switch]$SkipProbe
)

$ErrorActionPreference = "Stop"
$repoRoot = $PSScriptRoot
$defaultOutput = [string]::IsNullOrWhiteSpace($OutputDir)
if ($defaultOutput) {
  $OutputDir = Join-Path $repoRoot "dist/parley"
}

$exeName = if ($Runtime -like "win-*") { "parley.exe" } else { "parley" }
$stageRoot = Join-Path $repoRoot ".tmp/publish-stage"
$daemonStage = Join-Path $stageRoot "daemon"
$probeData = Join-Path $stageRoot "serve-probe"
$cliProject = Join-Path $repoRoot "src/daemon/Parley.Cli/Parley.Cli.csproj"

if (Test-Path $stageRoot) {
  Remove-Item $stageRoot -Recurse -Force
}

try {
  # 1) Build Obsidian plugin (type-check + production esbuild bundle)
  Write-Output "1/4 Building plugin (production)..."
  npm --prefix (Join-Path $repoRoot "src/plugin") run build
  if ($LASTEXITCODE -ne 0) {
    throw "Plugin build failed (exit $LASTEXITCODE)"
  }

  # 2) Publish single-file Release daemon
  $modeLabel = if ($SelfContained) { "self-contained" } else { "framework-dependent" }
  Write-Output "2/4 Publishing daemon ($Runtime, Release, single-file $modeLabel)..."
  $publishArgs = @(
    "publish", $cliProject,
    "-c", "Release",
    "-r", $Runtime,
    "-p:ParleySingleFile=true",
    "--nologo",
    "-v", "q",
    "-o", $daemonStage
  )
  if ($SelfContained) {
    $publishArgs += @("--self-contained", "true", "-p:EnableCompressionInSingleFile=true")
  } else {
    $publishArgs += @("--self-contained", "false")
  }
  & dotnet @publishArgs
  if ($LASTEXITCODE -ne 0) {
    throw "Daemon publish failed (exit $LASTEXITCODE)"
  }

  # Strip PDBs from the distributable folder.
  Get-ChildItem $daemonStage -Filter "*.pdb" | Remove-Item -Force

  $exePath = Join-Path $daemonStage $exeName
  if (-not (Test-Path $exePath)) {
    throw "Expected daemon binary not found: $exePath"
  }

  # 3) Verify daemon boots (--help + live Kestrel serve probe)
  if (-not $SkipProbe) {
    Write-Output "3/4 Verifying daemon (--help + serve probe)..."
    $usage = & $exePath --help 2>&1
    if ($LASTEXITCODE -ne 0 -or -not $usage) {
      throw "$exePath --help failed (exit $LASTEXITCODE)"
    }

    New-Item -ItemType Directory -Path $probeData -Force | Out-Null
    $startParams = @{
      FilePath     = $exePath
      ArgumentList = @("serve", "--app-data", $probeData)
      PassThru     = $true
    }
    if ($IsWindows) {
      $startParams.WindowStyle = "Hidden"
    }
    $proc = Start-Process @startParams
    try {
      $runtimeJson = Join-Path $probeData "runtime.json"
      $deadline = (Get-Date).AddSeconds(15)
      while (-not (Test-Path $runtimeJson) -and -not $proc.HasExited -and (Get-Date) -lt $deadline) {
        Start-Sleep -Milliseconds 250
      }
      if (-not (Test-Path $runtimeJson)) {
        throw "Serve probe failed: runtime.json not written within 15s (process exited=$($proc.HasExited))"
      }
    } finally {
      if (-not $proc.HasExited) {
        Stop-Process -Id $proc.Id -Force
      }
      $proc.WaitForExit()
    }
  } else {
    Write-Output "3/4 Skipping daemon probe (-SkipProbe)."
  }

  # 4) Replace only the shipped files. Never clean a user-supplied directory.
  Write-Output "4/4 Writing package to $OutputDir..."
  New-Item -ItemType Directory -Path $OutputDir -Force | Out-Null

  $pluginDir = Join-Path $repoRoot "src/plugin"
  $pluginAssets = @(
    (Join-Path $pluginDir "main.js"),
    (Join-Path $repoRoot "manifest.json"),
    (Join-Path $pluginDir "styles.css")
  )
  foreach ($src in $pluginAssets) {
    if (-not (Test-Path $src)) {
      throw "Missing plugin artifact: $src"
    }
    Copy-Item $src -Destination $OutputDir -Force
  }
  Copy-Item $exePath -Destination $OutputDir -Force
  Copy-Item (Join-Path $repoRoot "LICENSE"), (Join-Path $repoRoot "THIRD-PARTY-NOTICES.txt") -Destination $OutputDir -Force
  if ($defaultOutput) {
    $otherBinary = if ($exeName -eq "parley.exe") { "parley" } else { "parley.exe" }
    $stalePath = Join-Path $OutputDir $otherBinary
    if (Test-Path -LiteralPath $stalePath -PathType Leaf) {
      Remove-Item -LiteralPath $stalePath -Force
    }
  }

  Write-Output ""
  Write-Output "Published Parley plugin package to: $OutputDir"
  Get-ChildItem $OutputDir | Select-Object Name, @{ Name = "Size (KB)"; Expression = { [math]::Round($_.Length / 1KB, 1) } } | Format-Table -AutoSize
} finally {
  if (Test-Path $stageRoot) {
    Remove-Item $stageRoot -Recurse -Force -ErrorAction SilentlyContinue
  }
}
