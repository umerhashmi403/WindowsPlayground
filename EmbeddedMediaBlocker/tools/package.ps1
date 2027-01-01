<#
  Builds the zip to upload to Microsoft Partner Center (Edge Add-ons).

    powershell -ExecutionPolicy Bypass -File tools\package.ps1

  Writes dist\personal-embedded-media-blocker-<version>.zip with manifest.json at the root.
  Only the files listed below go in. The browser adds its own (_metadata,
  _ruleset1) to a folder that is loaded unpacked, and those must not ship.
#>
$ErrorActionPreference = 'Stop'

# The complete contents of the package. When you add a file, add it here.
$include = 'manifest.json', 'rules.json', 'icon_19.png', 'icon_128.png'

$root = Split-Path -Parent $PSScriptRoot
$src = Join-Path $root 'extension'
$files = $include | ForEach-Object { Join-Path $src $_ }
foreach ($f in $files) { if (-not (Test-Path $f)) { throw "Missing file: $f" } }

# Stop on malformed JSON, or a description over the store's limit.
$manifest = Get-Content (Join-Path $src 'manifest.json') -Raw -Encoding UTF8 | ConvertFrom-Json
Get-Content (Join-Path $src 'rules.json') -Raw -Encoding UTF8 | ConvertFrom-Json | Out-Null
if ($manifest.description.Length -gt 132) { throw "The description is $($manifest.description.Length) characters; the limit is 132." }

$dist = Join-Path $root 'dist'
New-Item -ItemType Directory -Force -Path $dist | Out-Null
$zipPath = Join-Path $dist ("personal-embedded-media-blocker-{0}.zip" -f $manifest.version)
if (Test-Path $zipPath) { Remove-Item $zipPath }
Compress-Archive -Path $files -DestinationPath $zipPath
Write-Host "Wrote $zipPath"
