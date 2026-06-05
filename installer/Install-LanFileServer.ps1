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
        (Join-Path $repoRoot "App"),
        $repoRoot,
        (Join-Path $repoRoot "publish"),
        (Join-Path $repoRoot "publish-output"),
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

function Test-ServiceExists {
    & sc.exe query LanFileServer *> $null
    return $LASTEXITCODE -eq 0
}

function Get-ServiceState {
    $output = & sc.exe query LanFileServer 2>$null
    if ($LASTEXITCODE -ne 0) {
        return ""
    }

    foreach ($line in $output) {
        if ($line -match "STATE\s+:\s+\d+\s+(\S+)") {
            return $Matches[1]
        }
    }

    return ""
}

function Stop-ExistingService {
    if (-not (Test-ServiceExists)) {
        return
    }

    $state = Get-ServiceState
    if ($state -ne "STOPPED") {
        Write-Host "Stopping existing LanFileServer service..."
        & sc.exe stop LanFileServer | Out-Null
    }

    $deadline = (Get-Date).AddSeconds(35)
    do {
        Start-Sleep -Milliseconds 500
        $state = Get-ServiceState
        if ($state -eq "STOPPED") {
            return
        }
    } while ((Get-Date) -lt $deadline)

    throw "LanFileServer service did not stop in time. Close the manager window or restart Windows, then run setup again."
}

function Stop-InstalledProcesses {
    param([string]$InstallDir)

    $normalizedInstallDir = [IO.Path]::GetFullPath($InstallDir).TrimEnd('\')
    $processes = Get-CimInstance Win32_Process -Filter "Name = 'LanFileServer.exe'" -ErrorAction SilentlyContinue |
        Where-Object {
            $_.ExecutablePath -and
            [IO.Path]::GetFullPath($_.ExecutablePath).StartsWith($normalizedInstallDir, [StringComparison]::OrdinalIgnoreCase)
        }

    foreach ($process in $processes) {
        Write-Host "Stopping old LanFileServer process $($process.ProcessId)..."
        Stop-Process -Id $process.ProcessId -Force -ErrorAction SilentlyContinue
    }
}

function Copy-AppFiles {
    param(
        [string]$SourceDir,
        [string]$InstallDir
    )

    $sourceFullPath = [IO.Path]::GetFullPath($SourceDir).TrimEnd('\')
    $installFullPath = [IO.Path]::GetFullPath($InstallDir).TrimEnd('\')
    if ([string]::Equals($sourceFullPath, $installFullPath, [StringComparison]::OrdinalIgnoreCase)) {
        return
    }

    $output = & robocopy.exe $SourceDir $InstallDir /MIR /R:2 /W:1
    if ($LASTEXITCODE -gt 7) {
        $message = ($output | Select-Object -Last 20) -join "`n"
        throw "Failed to copy app files.`n$message"
    }
}

Assert-Admin

$SourceDir = Find-SourceDir $SourceDir
$installDir = Join-Path $env:ProgramData "LanFileServer\App"
$configDir = Join-Path $env:ProgramData "LanFileServer\Config"

New-Item -ItemType Directory -Path $installDir -Force | Out-Null
New-Item -ItemType Directory -Path $configDir -Force | Out-Null

Stop-ExistingService
Stop-InstalledProcesses $installDir
Copy-AppFiles $SourceDir $installDir

$exe = Join-Path $installDir "LanFileServer.exe"
$binPath = '"' + $exe + '" --service'

$serviceExists = Test-ServiceExists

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

& reg.exe add "HKLM\Software\Classes\lanfileserver" /ve /d "URL:LanFileServer Protocol" /f | Out-Null
& reg.exe add "HKLM\Software\Classes\lanfileserver" /v "URL Protocol" /d "" /f | Out-Null
& reg.exe add "HKLM\Software\Classes\lanfileserver" /v Icon /d $exe /f | Out-Null
& reg.exe add "HKLM\Software\Classes\lanfileserver\shell\open\command" /ve /d "`"$exe`" `"%1`"" /f | Out-Null

Run-Sc start LanFileServer

Write-Host ""
Write-Host "LanFileServer installed."
Write-Host "Source: $SourceDir"
Write-Host "App: $installDir"
Write-Host "Config: $configDir"
Write-Host "Service: LanFileServer"
Write-Host "Context menu: Share with LanFileServer"
Write-Host "URL protocol: lanfileserver://"
