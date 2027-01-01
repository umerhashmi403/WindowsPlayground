<#
  Builds the zip to upload to Microsoft Partner Center (Edge Add-ons).

    powershell -ExecutionPolicy Bypass -File tools\package.ps1

  Writes dist\docs-image-blocker-<version>.zip with manifest.json at the root.
  Uses forward slashes in entry names: Compress-Archive in Windows PowerShell
  5.1 writes backslashes, which store validators can reject.
#>
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.IO.Compression
Add-Type -AssemblyName System.IO.Compression.FileSystem

$root = Split-Path -Parent $PSScriptRoot
$src = Join-Path $root 'extension'
$manifest = Get-Content (Join-Path $src 'manifest.json') -Raw | ConvertFrom-Json
if ($manifest.PSObject.Properties.Name -contains 'key') { throw 'manifest.json has a "key" field; remove it before uploading.' }

$dist = Join-Path $root 'dist'
New-Item -ItemType Directory -Force -Path $dist | Out-Null
$zipPath = Join-Path $dist ("docs-image-blocker-{0}.zip" -f $manifest.version)
if (Test-Path $zipPath) { Remove-Item $zipPath }

$zip = [System.IO.Compression.ZipFile]::Open($zipPath, [System.IO.Compression.ZipArchiveMode]::Create)
try {
  Get-ChildItem -Path $src -Recurse -File | ForEach-Object {
    $rel = $_.FullName.Substring($src.Length + 1).Replace('\', '/')
    # The browser adds this folder when the extension is loaded unpacked; the store rejects it.
    if ($rel -like '_metadata/*') { return }
    [System.IO.Compression.ZipFileExtensions]::CreateEntryFromFile($zip, $_.FullName, $rel, [System.IO.Compression.CompressionLevel]::Optimal) | Out-Null
  }
} finally {
  $zip.Dispose()
}
Write-Host "Wrote $zipPath"
