# Publish the Parley daemon as single-file executables (framework-dependent + self-contained win-x64).
# Relies on the opt-in ParleySingleFile property in Parley.Cli.csproj; the default publish stays
# multi-file (the POSIX test fixture publishes Parley.Cli directly and expects that layout).
# Usage: pwsh -NoLogo -NoProfile -File scripts/publish-singlefile.ps1 [-Root <dir>]
param(
  [string]$Root = ""
)
$ErrorActionPreference = "Stop"
$repoRoot = Split-Path $PSScriptRoot -Parent
if ([string]::IsNullOrWhiteSpace($Root)) { $Root = Join-Path $repoRoot "artifacts/singlefile" }
if (Test-Path $Root) { Remove-Item $Root -Recurse -Force }

$cliProject = Join-Path $repoRoot "src/daemon/Parley.Cli/Parley.Cli.csproj"
$commonArgs = @("publish", $cliProject, "-c", "Release", "-r", "win-x64", "-p:ParleySingleFile=true", "--nologo", "-v", "q")

# 1) Framework-dependent single file — needs the .NET 11 runtime on the target machine.
Write-Output "publishing framework-dependent (win-x64)..."
$fddDir = Join-Path $Root "fdd"
& dotnet @commonArgs --self-contained false -o $fddDir
if ($LASTEXITCODE -ne 0) { throw "FDD publish failed (exit $LASTEXITCODE)" }

# 2) Self-contained single file — compressed; runs on any Windows x64 without a runtime.
Write-Output "publishing self-contained (win-x64)..."
$scDir = Join-Path $Root "self-contained"
& dotnet @commonArgs --self-contained true -p:EnableCompressionInSingleFile=true -o $scDir
if ($LASTEXITCODE -ne 0) { throw "Self-contained publish failed (exit $LASTEXITCODE)" }
# Clean production set: strip PDBs.
Get-ChildItem $Root -Recurse -Filter "*.pdb" | Remove-Item -Force

# 3) Verify each bundle loads: --help must print usage and exit 0 (apphost + bundle resolution).
foreach ($dir in @($fddDir, $scDir)) {
  $exe = Join-Path $dir "parley.exe"
  $usage = & $exe --help 2>&1
  if ($LASTEXITCODE -ne 0 -or -not $usage) { throw "$exe --help failed (exit $LASTEXITCODE)" }
}

# 4) Serve probe: the FDD bundle must actually boot the daemon (Kestrel + runtime.json lockfile).
Write-Output "serve probe (fdd)..."
$probeData = Join-Path $Root "serve-probe"
New-Item -ItemType Directory -Path $probeData -Force | Out-Null
$proc = Start-Process -FilePath (Join-Path $fddDir "parley.exe") -ArgumentList @("serve", "--app-data", $probeData) -PassThru -WindowStyle Hidden
try {
  $deadline = (Get-Date).AddSeconds(15)
  while (-not (Test-Path (Join-Path $probeData "runtime.json")) -and -not $proc.HasExited -and (Get-Date) -lt $deadline) { Start-Sleep -Milliseconds 250 }
  if (-not (Test-Path (Join-Path $probeData "runtime.json"))) { throw "serve probe: runtime.json not written within 15s (process exited=$($proc.HasExited))" }
} finally {
  if (-not $proc.HasExited) { Stop-Process -Id $proc.Id -Force }
  $proc.WaitForExit()
}

$fddMb = [math]::Round((Get-Item (Join-Path $fddDir "parley.exe")).Length / 1MB, 1)
$scMb = [math]::Round((Get-Item (Join-Path $scDir "parley.exe")).Length / 1MB, 1)
Write-Output "OK fdd=$fddDir\parley.exe (${fddMb} MB) self-contained=$scDir\parley.exe (${scMb} MB)"