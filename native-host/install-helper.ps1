param(
  [string]$ExtensionId,
  [switch]$AiOnly,
  [switch]$Yes
)

$ErrorActionPreference = 'Stop'

$HostDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$CsPath = Join-Path $HostDir 'DragImageHelper.cs'
$ExePath = Join-Path $HostDir 'DragImageHelper.exe'
$BgWorkerPath = Join-Path $HostDir 'bg_worker.py'
$ReqPath = Join-Path $HostDir 'requirements.txt'
$ManifestPath = Join-Path $HostDir 'com.dragimage.helper.json'
$HostName = 'com.dragimage.helper'
$DragHome = Join-Path $env:USERPROFILE '.dragimage'
$VenvDir = Join-Path $DragHome 'venv'
$VenvPy = Join-Path $VenvDir 'Scripts\python.exe'

function Test-ValidPython {
  param([string]$PyExe)
  if (-not $PyExe -or -not (Test-Path $PyExe)) { return $false }
  if ($PyExe -match '\\WindowsApps\\') { return $false }
  try {
    $verOk = & $PyExe -c "import sys; print(1 if sys.version_info >= (3, 10) else 0)" 2>$null
    return ($LASTEXITCODE -eq 0 -and ($verOk -match '^1'))
  } catch {
    return $false
  }
}

function Find-SystemPython {
  if (Test-ValidPython $VenvPy) { return $VenvPy }

  $searchRoots = @(
    @{ Base = (Join-Path $env:LOCALAPPDATA 'Python'); Mask = 'pythoncore-*' },
    @{ Base = (Join-Path $env:LOCALAPPDATA 'Programs\Python'); Mask = 'Python*' },
    @{ Base = 'C:\'; Mask = 'Python*' },
    @{ Base = (Join-Path $env:ProgramFiles 'Python'); Mask = 'Python*' }
  )
  foreach ($entry in $searchRoots) {
    if (Test-Path $entry.Base) {
      $dirs = Get-ChildItem -Path $entry.Base -Directory -Filter $entry.Mask -ErrorAction SilentlyContinue |
        Sort-Object Name -Descending
      foreach ($d in $dirs) {
        $cand = Join-Path $d.FullName 'python.exe'
        if (Test-ValidPython $cand) { return $cand }
      }
    }
  }

  $pyLauncher = Get-Command py -ErrorAction SilentlyContinue
  if ($pyLauncher) {
    try {
      $exeOut = (& py -3 -c "import sys; print(sys.executable)" 2>$null | Select-Object -First 1)
      if ($exeOut -and (Test-ValidPython $exeOut.Trim())) { return $exeOut.Trim() }
    } catch {}
  }

  $pathCmds = Get-Command python -All -ErrorAction SilentlyContinue
  foreach ($cmd in $pathCmds) {
    if (Test-ValidPython $cmd.Source) { return $cmd.Source }
  }
  return $null
}

function Install-LatestPythonWindows {
  Write-Host ""
  Write-Host "No se detecto Python (>= 3.10) en esta PC." -ForegroundColor Yellow
  if (-not $Yes) {
    $ans = Read-Host "Deseas instalar la ultima version de Python para Windows ahora? [S/n]"
    if ($ans -and $ans.Trim().ToLowerInvariant() -notin @('s', 'si', 'y', 'yes')) {
      Write-Host "Instalacion de Python omitida. El estante funcionara en modo Original." -ForegroundColor Gray
      return $null
    }
  }

  $winget = Get-Command winget -ErrorAction SilentlyContinue
  if ($winget) {
    Write-Host "Instalando Python oficial via winget..." -ForegroundColor Cyan
    foreach ($pkgId in @('Python.Python.3.13', 'Python.Python.3.12', 'Python.Python.3.11')) {
      & winget install --id $pkgId -e --source winget --accept-package-agreements --accept-source-agreements
      $found = Find-SystemPython
      if ($found) { return $found }
    }
  }

  Write-Host "Abriendo pagina oficial de descarga de Python para Windows..." -ForegroundColor Cyan
  Start-Process "https://www.python.org/downloads/windows/"
  Write-Host "1. Descarga e instala Python (marca 'Add python.exe to PATH')." -ForegroundColor Gray
  Write-Host "2. Cuando termine la instalacion, presiona Enter aqui para continuar..." -ForegroundColor Gray
  Read-Host | Out-Null
  return (Find-SystemPython)
}

function Install-AiDependencies {
  Write-Host ""
  Write-Host "=== Configurando IA local (rembg + Super-Resolucion GPU) ===" -ForegroundColor Cyan

  $py = Find-SystemPython
  if (-not $py) {
    $py = Install-LatestPythonWindows
  }
  if (-not $py) {
    Write-Host "Python no disponible. Puedes activar la IA luego desde el popup de DragImage." -ForegroundColor Yellow
    return $false
  }

  Write-Host "Python detectado: $py" -ForegroundColor Gray
  $targetPy = $py

  if ($py -ne $VenvPy) {
    if (-not (Test-Path $DragHome)) {
      New-Item -ItemType Directory -Path $DragHome -Force | Out-Null
    }
    if (-not (Test-Path $VenvPy)) {
      Write-Host "Creando entorno aislado de IA en $VenvDir..." -ForegroundColor Yellow
      & $py -m venv $VenvDir
    }
    if (Test-ValidPython $VenvPy) {
      $targetPy = $VenvPy
    }
  }

  $checkBefore = & $targetPy $BgWorkerPath --check 2>$null
  if ($LASTEXITCODE -ne 0) {
    Write-Host "Instalando paquetes IA (rembg, onnxruntime, pillow, numpy, scipy)..." -ForegroundColor Yellow
    & $targetPy -m pip install --upgrade pip
    if (Test-Path $ReqPath) {
      & $targetPy -m pip install -r $ReqPath
    } else {
      & $targetPy -m pip install rembg onnxruntime pillow numpy scipy
    }
    if ($LASTEXITCODE -ne 0) {
      Write-Warning "Hubo un problema instalando los paquetes IA con pip."
      return $false
    }
  }

  $checkAfter = & $targetPy $BgWorkerPath --check 2>$null
  if ($LASTEXITCODE -ne 0) {
    Write-Warning "La verificacion de paquetes IA fallo: $checkAfter"
    return $false
  }

  Write-Host "Descargando/verificando modelos IA (isnet-general-use + upscayl-ncnn)..." -ForegroundColor Yellow
  & $targetPy $BgWorkerPath --warmup 2>$null | Out-Null

  Write-Host "IA local lista en: $targetPy" -ForegroundColor Green
  return $true
}

if (-not $AiOnly) {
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
}

if (Test-Path $BgWorkerPath) {
  Install-AiDependencies | Out-Null
}

Write-Host ""
Write-Host "Listo. Recarga tus pestanas o el popup de Chrome para usar DragImage." -ForegroundColor Cyan
