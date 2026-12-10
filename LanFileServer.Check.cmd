@echo off
setlocal
cd /d "%~dp0"
powershell -NoProfile -ExecutionPolicy Bypass -File ".\scripts\Invoke-LocalCi.ps1"
set "result=%errorlevel%"
pause
exit /b %result%
