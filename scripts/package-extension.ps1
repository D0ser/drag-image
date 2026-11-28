$ErrorActionPreference = 'Stop'

$RootDir = Split-Path -Parent (Split-Path -Parent $MyInvocation.MyCommand.Path)
$DistDir = Join-Path $RootDir 'dist'
$ZipPath = Join-Path $DistDir 'dragimage-chrome-extension.zip'

New-Item -ItemType Directory -Force -Path $DistDir | Out-Null
if (Test-Path $ZipPath) {
  Remove-Item -Path $ZipPath -Force
}

$StageDir = Join-Path ([System.IO.Path]::GetTempPath()) ("dragimage-pkg-" + [System.Guid]::NewGuid().ToString("N").Substring(0, 8))
New-Item -ItemType Directory -Force -Path $StageDir | Out-Null

Add-Type -AssemblyName System.IO.Compression.FileSystem

try {
  Copy-Item -Path (Join-Path $RootDir 'manifest.json') -Destination $StageDir
  Copy-Item -Path (Join-Path $RootDir 'src') -Destination (Join-Path $StageDir 'src') -Recurse
  Copy-Item -Path (Join-Path $RootDir 'icons') -Destination (Join-Path $StageDir 'icons') -Recurse

  [System.IO.Compression.ZipFile]::CreateFromDirectory(
    $StageDir,
    $ZipPath,
    [System.IO.Compression.CompressionLevel]::Optimal,
    $false
  )
  Write-Output "Packaged extension to $ZipPath"
} finally {
  if (Test-Path $StageDir) {
    Remove-Item -Path $StageDir -Recurse -Force -ErrorAction SilentlyContinue
  }
}
