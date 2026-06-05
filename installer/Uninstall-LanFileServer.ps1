$ErrorActionPreference = "Stop"

function Assert-Admin {
    $identity = [Security.Principal.WindowsIdentity]::GetCurrent()
    $principal = New-Object Security.Principal.WindowsPrincipal($identity)
    if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
        throw "Please run this uninstaller as Administrator."
    }
}

Assert-Admin

& sc.exe stop LanFileServer | Out-Null
Start-Sleep -Seconds 2
& sc.exe delete LanFileServer | Out-Null

Remove-Item -LiteralPath "HKLM:\Software\Classes\*\shell\LanFileServerTempShare" -Recurse -Force -ErrorAction SilentlyContinue
Remove-Item -LiteralPath "HKLM:\Software\Classes\Directory\shell\LanFileServerTempShare" -Recurse -Force -ErrorAction SilentlyContinue
Remove-Item -LiteralPath "HKLM:\Software\Classes\Folder\shell\LanFileServerTempShare" -Recurse -Force -ErrorAction SilentlyContinue
Remove-Item -LiteralPath "HKLM:\Software\Classes\lanfileserver" -Recurse -Force -ErrorAction SilentlyContinue

Write-Host "LanFileServer service and context menu removed."
Write-Host "Config is kept at C:\ProgramData\LanFileServer\Config."
