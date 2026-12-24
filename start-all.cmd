@echo off
REM NKS WebDev Console — starts Electron with hot reload in its own window.
REM For the daemon as well use run.cmd.

setlocal
cd /d "%~dp0"

echo [start-all] Launching Electron...
start "NKS WDC - Electron" cmd /k "cd /d %~dp0src\frontend && npm run dev"

echo.
echo [start-all] Launched.
echo    - Electron:    opens automatically
echo.
endlocal
