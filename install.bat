@echo off
setlocal
cd /d "%~dp0"
echo.
echo  === DragImage - Instalador del Asistente Nativo de Windows ===
echo.
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0native-host\install-helper.ps1" %*
echo.
pause
