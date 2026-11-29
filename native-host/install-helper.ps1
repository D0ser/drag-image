param(
  [string]$ExtensionId
)

$ErrorActionPreference = 'Stop'

$HostDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$CsPath = Join-Path $HostDir 'DragImageHelper.cs'
$ExePath = Join-Path $HostDir 'DragImageHelper.exe'
$BgWorkerPath = Join-Path $HostDir 'bg_worker.py'
$ManifestPath = Join-Path $HostDir 'com.dragimage.helper.json'
$HostName = 'com.dragimage.helper'

if ([string]::IsNullOrWhiteSpace($ExtensionId) -and (Test-Path $ManifestPath)) {
  try {
    $existing = Get-Content $ManifestPath -Raw | ConvertFrom-Json
    if ($existing.allowed_origins -and $existing.allowed_origins.Count -gt 0) {
      if ($existing.allowed_origins[0] -match 'chrome-extension://([a-p]{32})/') {
        $ExtensionId = $Matches[1]
      }
    }
  } catch {
    # Ignore malformed manifest
  }
}

if ([string]::IsNullOrWhiteSpace($ExtensionId)) {
  Write-Host "Para vincular el asistente nativo con Chrome necesitas el ID de la extension DragImage." -ForegroundColor Cyan
  Write-Host "Puedes copiarlo desde chrome://extensions/ o desde el popup de la extension." -ForegroundColor Gray
  $ExtensionId = (Read-Host "Pega el ID de la extension (32 letras)").Trim()
}

$ExtensionId = $ExtensionId.Trim()
if ($ExtensionId -notmatch '^[a-p]{32}$') {
  Write-Error "ID de extension invalido: '$ExtensionId'. Debe tener 32 letras minusculas (a-p)."
  exit 1
}

$needsBuild = -not (Test-Path $ExePath)
if (-not $needsBuild) {
  $csItem = Get-Item $CsPath
  $exeItem = Get-Item $ExePath
  if ($csItem.LastWriteTimeUtc -gt $exeItem.LastWriteTimeUtc) {
    $needsBuild = $true
  }
}

if ($needsBuild) {
  $running = Get-Process -Name 'DragImageHelper' -ErrorAction SilentlyContinue
  if ($running) {
    Write-Host "Cerrando instancia previa de DragImageHelper..." -ForegroundColor Yellow
    $running | Stop-Process -Force -ErrorAction SilentlyContinue
    Start-Sleep -Milliseconds 350
  }
  $csc = Get-ChildItem "$env:SystemRoot\Microsoft.NET\Framework64\v4.*\csc.exe" -ErrorAction SilentlyContinue |
    Select-Object -First 1 -ExpandProperty FullName
  if (-not $csc) {
    $csc = Get-ChildItem "$env:SystemRoot\Microsoft.NET\Framework\v4.*\csc.exe" -ErrorAction SilentlyContinue |
      Select-Object -First 1 -ExpandProperty FullName
  }
  if (-not $csc) {
    Write-Error "No se encontro csc.exe (.NET Framework 4.x) para compilar DragImageHelper.exe."
    exit 1
  }

  Write-Host "Compilando DragImageHelper.exe..." -ForegroundColor Yellow
  & $csc /nologo /optimize /target:winexe `
    /r:System.Windows.Forms.dll `
    /r:System.Drawing.dll `
    /r:System.Web.Extensions.dll `
    "/out:$ExePath" "$CsPath"
  if ($LASTEXITCODE -ne 0) {
    Write-Error "Error compilando DragImageHelper.cs"
    exit $LASTEXITCODE
  }
}

$manifestObj = [ordered]@{
  name = $HostName
  description = "DragImage Windows Native Drag Helper (CF_HDROP)"
  path = $ExePath
  type = "stdio"
  allowed_origins = @(
    "chrome-extension://$ExtensionId/"
  )
}

$manifestJson = $manifestObj | ConvertTo-Json -Depth 4
[System.IO.File]::WriteAllText($ManifestPath, $manifestJson, (New-Object System.Text.UTF8Encoding($false)))

$regKey = "HKCU:\Software\Google\Chrome\NativeMessagingHosts\$HostName"
if (-not (Test-Path $regKey)) {
  New-Item -Path $regKey -Force | Out-Null
}
Set-ItemProperty -Path $regKey -Name '(Default)' -Value $ManifestPath

Write-Host ""
Write-Host "Asistente nativo instalado correctamente." -ForegroundColor Green
Write-Host "  Ejecutable : $ExePath"
Write-Host "  Manifiesto : $ManifestPath"
Write-Host "  Registro   : $regKey"
if (Test-Path $BgWorkerPath) {
  Write-Host "  Worker IA  : $BgWorkerPath"
  $pyCandidate = Get-ChildItem "$env:LOCALAPPDATA\Python\pythoncore-*\python.exe" -ErrorAction SilentlyContinue |
    Sort-Object FullName -Descending | Select-Object -First 1 -ExpandProperty FullName
  if (-not $pyCandidate) {
    $pyCandidate = Get-ChildItem "$env:LOCALAPPDATA\Programs\Python\Python*\python.exe" -ErrorAction SilentlyContinue |
      Sort-Object FullName -Descending | Select-Object -First 1 -ExpandProperty FullName
  }
  if ($pyCandidate) {
    $checkOut = & $pyCandidate $BgWorkerPath --check 2>$null
    Write-Host "  Python IA  : $pyCandidate ($checkOut)" -ForegroundColor Gray
  } else {
    Write-Host "  Python IA  : No detectado automaticamente (modo Original seguira funcionando)." -ForegroundColor Yellow
  }
}
Write-Host ""
Write-Host "Ya puedes recargar tus pestanas en Chrome y arrastrar imagenes directamente a tu editor favorito." -ForegroundColor Cyan
