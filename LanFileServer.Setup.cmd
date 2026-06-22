@echo off
net session >nul 2>&1
if %errorlevel% neq 0 (
    powershell -NoProfile -ExecutionPolicy Bypass -Command "Start-Process -FilePath '%~f0' -Verb RunAs"
    exit /b
)

cd /d "%~dp0"
set "SOURCE_DIR="
set "HAS_DOTNET_SDK="

if exist ".\App\LanFileServer.exe" (
    set "SOURCE_DIR=%~dp0App"
    goto install
)

if exist ".\LanFileServer.csproj" (
    where dotnet >nul 2>&1
    if not errorlevel 1 (
        for /f "delims=" %%S in ('dotnet --list-sdks 2^>nul') do set "HAS_DOTNET_SDK=1"
    )
)

if defined HAS_DOTNET_SDK (
    echo Publishing the latest source before installation...
    powershell -NoProfile -ExecutionPolicy Bypass -File ".\installer\Publish-Windows.ps1"
    if errorlevel 1 goto failed
    set "SOURCE_DIR=%~dp0publish"
    goto install
)

if exist ".\publish\LanFileServer.exe" (
    set "SOURCE_DIR=%~dp0publish"
    goto install
)

echo Cannot find an installable LanFileServer.exe.
echo Install the .NET SDK to publish the development source, or use LanFileServer-Install.zip.
goto failed

:install
powershell -NoProfile -ExecutionPolicy Bypass -File ".\installer\Install-LanFileServer.ps1" -SourceDir "%SOURCE_DIR%"
if errorlevel 1 goto failed
goto done

:failed
echo.
echo Setup failed.
pause
exit /b 1

:done
pause
