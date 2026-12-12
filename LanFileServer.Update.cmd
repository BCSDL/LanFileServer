@echo off
setlocal
cd /d "%~dp0"
if not exist ".\App\LanFileServer.exe" (
    if not exist ".\LanFileServer.csproj" goto failed
    powershell.exe -NoProfile -ExecutionPolicy Bypass -File ".\installer\Publish-Windows.ps1"
    if errorlevel 1 goto failed
)
powershell.exe -NoProfile -ExecutionPolicy Bypass -File ".\installer\Update-LanFileServer.ps1"
if errorlevel 1 goto failed
pause
exit /b 0
:failed
echo Update failed. Check the service status and the recovery folder before retrying.
pause
exit /b 1
