$ErrorActionPreference = 'Stop'

$HostDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$ManifestPath = Join-Path $HostDir 'com.dragimage.helper.json'
$ExePath = Join-Path $HostDir 'DragImageHelper.exe'
$HostName = 'com.dragimage.helper'
$RegKey = "HKCU:\Software\Google\Chrome\NativeMessagingHosts\$HostName"

$running = Get-Process -Name 'DragImageHelper' -ErrorAction SilentlyContinue
if ($running) {
  Write-Host "Deteniendo DragImageHelper.exe..." -ForegroundColor Yellow
  $running | Stop-Process -Force -ErrorAction SilentlyContinue
  Start-Sleep -Milliseconds 300
}

if (Test-Path $RegKey) {
  Remove-Item -Path $RegKey -Force
  Write-Host "Registro eliminado: $RegKey" -ForegroundColor Green
}

if (Test-Path $ManifestPath) {
  Remove-Item -Path $ManifestPath -Force
  Write-Host "Manifiesto eliminado: $ManifestPath" -ForegroundColor Green
}

if (Test-Path $ExePath) {
  Remove-Item -Path $ExePath -Force
  Write-Host "Ejecutable eliminado: $ExePath" -ForegroundColor Green
}

Write-Host "Asistente nativo de DragImage desinstalado correctamente." -ForegroundColor Cyan
