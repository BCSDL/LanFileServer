param(
    [string]$SourceDir
)

$ErrorActionPreference = "Stop"

function Assert-Admin {
    $identity = [Security.Principal.WindowsIdentity]::GetCurrent()
    $principal = New-Object Security.Principal.WindowsPrincipal($identity)
    if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
        throw "Please run this installer as Administrator."
    }
}

function Find-SourceDir {
    param([string]$RequestedSourceDir)

    if ($RequestedSourceDir) {
        return (Resolve-Path $RequestedSourceDir).Path
    }

    $repoRoot = (Resolve-Path (Join-Path $PSScriptRoot "..")).Path
    $candidates = @(
        $repoRoot,
        (Join-Path $repoRoot "publish"),
        (Join-Path $repoRoot "dist\LanFileServer"),
        (Join-Path $repoRoot "publish-check2"),
        (Join-Path $repoRoot "publish-check"),
        (Join-Path $repoRoot "bin\Release\net10.0-windows\win-x64\publish"),
        (Join-Path $repoRoot "bin\Release\net10.0-windows")
    )

    foreach ($candidate in $candidates) {
        if (Test-Path (Join-Path $candidate "LanFileServer.exe")) {
            return (Resolve-Path $candidate).Path
        }
    }

    throw "Cannot find LanFileServer.exe. Publish first, or pass -SourceDir <publish-folder>."
}

function Run-Sc {
    param([Parameter(ValueFromRemainingArguments = $true)][string[]]$Args)
    & sc.exe @Args | Out-Null
}

Assert-Admin

$SourceDir = Find-SourceDir $SourceDir
$installDir = Join-Path $env:ProgramData "LanFileServer\App"
$configDir = Join-Path $env:ProgramData "LanFileServer\Config"

New-Item -ItemType Directory -Path $installDir -Force | Out-Null
New-Item -ItemType Directory -Path $configDir -Force | Out-Null

Run-Sc stop LanFileServer
Start-Sleep -Seconds 2

Copy-Item -Path (Join-Path $SourceDir "*") -Destination $installDir -Recurse -Force

$exe = Join-Path $installDir "LanFileServer.exe"
$binPath = '"' + $exe + '" --service'

$serviceExists = $false
& sc.exe query LanFileServer | Out-Null
if ($LASTEXITCODE -eq 0) {
    $serviceExists = $true
}

if ($serviceExists) {
    Run-Sc config LanFileServer binPath= $binPath start= auto DisplayName= "LanFileServer"
} else {
    Run-Sc create LanFileServer binPath= $binPath start= auto DisplayName= "LanFileServer"
}

Run-Sc description LanFileServer "LAN file access backend service"

$menuTargets = @(
    "HKLM\Software\Classes\*\shell\LanFileServerTempShare",
    "HKLM\Software\Classes\Directory\shell\LanFileServerTempShare",
    "HKLM\Software\Classes\Folder\shell\LanFileServerTempShare"
)

foreach ($target in $menuTargets) {
    & reg.exe add $target /ve /d "Share with LanFileServer" /f | Out-Null
    & reg.exe add $target /v Icon /d $exe /f | Out-Null
    & reg.exe add "$target\command" /ve /d "`"$exe`" --share `"%1`"" /f | Out-Null
}

Run-Sc start LanFileServer

Write-Host ""
Write-Host "LanFileServer installed."
Write-Host "Source: $SourceDir"
Write-Host "App: $installDir"
Write-Host "Config: $configDir"
Write-Host "Service: LanFileServer"
Write-Host "Context menu: Share with LanFileServer"
