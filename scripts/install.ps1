# Install Parley into an Obsidian vault (default) or globally (-Global).
# Usage:
#   ./install.ps1 -Vault "C:\path\to\vault" [-Version 0.1.0]
#   ./install.ps1 -Global [-InstallDir "C:\custom\bin"] [-AddToPath] [-Version 0.1.0]
param(
  [string]$Vault = "",
  [switch]$Global,
  [string]$InstallDir = "",
  [switch]$AddToPath,
  [string]$Version = "latest"
)

$ErrorActionPreference = "Stop"

if (-not $Global) {
  if ([string]::IsNullOrWhiteSpace($Vault)) {
    if (Test-Path (Join-Path (Get-Location) ".obsidian") -PathType Container) {
      $Vault = (Get-Location).Path
    } else {
      $Vault = Read-Host "Path to Obsidian vault"
    }
  }
  if ([string]::IsNullOrWhiteSpace($Vault) -or -not (Test-Path $Vault -PathType Container)) {
    throw "Vault directory not found: '$Vault'. Pass -Vault <path> or use -Global."
  }
}

$repo = "ozzyrys/obsidian-parley"
$archive = "parley-win-x64.zip"
$baseUrl = if ($Version -eq "latest") {
  "https://github.com/$repo/releases/latest/download"
} else {
  "https://github.com/$repo/releases/download/$Version"
}

$tmp = Join-Path ([IO.Path]::GetTempPath()) ("parley-install-" + [Guid]::NewGuid().ToString("N"))
New-Item -ItemType Directory -Path $tmp -Force | Out-Null

try {
  $archivePath = Join-Path $tmp $archive
  $sumsPath = Join-Path $tmp "SHA256SUMS"

  Write-Host "Downloading $archive and SHA256SUMS ($Version)..."
  Invoke-WebRequest -Uri "$baseUrl/$archive" -OutFile $archivePath -UseBasicParsing
  Invoke-WebRequest -Uri "$baseUrl/SHA256SUMS" -OutFile $sumsPath -UseBasicParsing

  $expectedLine = Get-Content $sumsPath | Where-Object { $_ -match "\s+\*?$([regex]::Escape($archive))$" } | Select-Object -First 1
  if (-not $expectedLine) {
    throw "No checksum entry for $archive in SHA256SUMS."
  }
  $expectedHash = ($expectedLine -split '\s+')[0].ToLowerInvariant()
  $actualHash = (Get-FileHash -Path $archivePath -Algorithm SHA256).Hash.ToLowerInvariant()
  if ($actualHash -ne $expectedHash) {
    throw "SHA-256 mismatch for $archive (expected $expectedHash, got $actualHash)."
  }
  Write-Host "SHA-256 verified."

  $extractDir = Join-Path $tmp "extract"
  Expand-Archive -Path $archivePath -DestinationPath $extractDir -Force
  $bundleDir = Join-Path $extractDir "parley"
  if (-not (Test-Path (Join-Path $bundleDir "parley.exe"))) {
    throw "Archive did not contain parley/parley.exe."
  }

  if (-not $Global) {
    $pluginDir = Join-Path $Vault ".obsidian/plugins/parley"
    New-Item -ItemType Directory -Path $pluginDir -Force | Out-Null
    Get-ChildItem -Path $bundleDir -File | ForEach-Object {
      Copy-Item -LiteralPath $_.FullName -Destination $pluginDir -Force
    }
    Write-Host "Installed Parley (plugin + daemon) into: $pluginDir"
    Write-Host "Reload Obsidian and enable Parley in Settings -> Community plugins."
    return
  }

  if ([string]::IsNullOrWhiteSpace($InstallDir)) {
    $InstallDir = Join-Path $HOME ".parley/bin"
  }
  New-Item -ItemType Directory -Path $InstallDir -Force | Out-Null
  Copy-Item -LiteralPath (Join-Path $bundleDir "parley.exe") -Destination $InstallDir -Force
  foreach ($doc in @("LICENSE", "THIRD-PARTY-NOTICES.txt")) {
    $src = Join-Path $bundleDir $doc
    if (Test-Path $src) {
      Copy-Item -LiteralPath $src -Destination $InstallDir -Force
    }
  }

  $installedExe = Join-Path $InstallDir "parley.exe"
  if ($AddToPath) {
    $userPath = [Environment]::GetEnvironmentVariable("Path", "User")
    $entries = @($userPath -split ';' | Where-Object { $_ -ne "" })
    if ($entries -notcontains $InstallDir) {
      $newPath = ($entries + $InstallDir) -join ';'
      [Environment]::SetEnvironmentVariable("Path", $newPath, "User")
      Write-Host "Added $InstallDir to your user PATH."
    }
    Write-Host "Installed parley.exe to: $installedExe"
    Write-Host "Restart Obsidian (if open) so it picks up the updated PATH."
  } else {
    Write-Host "Installed parley.exe to: $installedExe"
    Write-Host "Set 'Daemon binary path' in Parley settings to that path, or re-run with -Global -AddToPath."
  }
} finally {
  if (Test-Path $tmp) {
    Remove-Item -LiteralPath $tmp -Recurse -Force -ErrorAction SilentlyContinue
  }
}
