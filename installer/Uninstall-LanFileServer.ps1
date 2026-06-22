$ErrorActionPreference = "Stop"

function Assert-Admin {
    $identity = [Security.Principal.WindowsIdentity]::GetCurrent()
    $principal = New-Object Security.Principal.WindowsPrincipal($identity)
    if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
        throw "Please run this uninstaller as Administrator."
    }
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
        if ($line -match "STATE\s+:\s+(\d+)") {
            switch ($Matches[1]) {
                "1" { return "STOPPED" }
                "2" { return "START_PENDING" }
                "3" { return "STOP_PENDING" }
                "4" { return "RUNNING" }
                default { return $Matches[1] }
            }
        }
    }

    return ""
}

function Get-ServiceProcessId {
    $output = & sc.exe queryex LanFileServer 2>$null
    if ($LASTEXITCODE -ne 0) {
        return 0
    }

    foreach ($line in $output) {
        if ($line -match "PID\s+:\s+(\d+)") {
            return [int]$Matches[1]
        }
    }

    return 0
}

function Stop-InstalledProcesses {
    param([string]$InstallDir)

    if (-not (Test-Path -LiteralPath $InstallDir)) {
        return
    }

    $normalizedInstallDir = [IO.Path]::GetFullPath($InstallDir).TrimEnd('\')
    $processes = Get-CimInstance Win32_Process -Filter "Name = 'LanFileServer.exe'" -ErrorAction SilentlyContinue |
        Where-Object {
            $_.ExecutablePath -and
            [IO.Path]::GetFullPath($_.ExecutablePath).StartsWith($normalizedInstallDir, [StringComparison]::OrdinalIgnoreCase)
        }

    foreach ($process in $processes) {
        Write-Host "Stopping LanFileServer process $($process.ProcessId)..."
        Stop-Process -Id $process.ProcessId -Force -ErrorAction SilentlyContinue
    }
}

function Stop-ServiceForRemoval {
    param([string]$InstallDir)

    if (-not (Test-ServiceExists)) {
        return
    }

    $state = Get-ServiceState
    if ($state -ne "STOPPED") {
        Write-Host "Stopping LanFileServer service..."
        & sc.exe stop LanFileServer | Out-Null
    }

    $deadline = (Get-Date).AddSeconds(12)
    do {
        Start-Sleep -Milliseconds 500
        if ((Get-ServiceState) -eq "STOPPED") {
            return
        }
    } while ((Get-Date) -lt $deadline)

    $pid = Get-ServiceProcessId
    if ($pid -gt 0) {
        Write-Host "Force stopping LanFileServer service process $pid..."
        Stop-Process -Id $pid -Force -ErrorAction SilentlyContinue
    }

    Stop-InstalledProcesses $InstallDir
}

function Wait-ServiceDeleted {
    param([int]$TimeoutSeconds = 30)

    $deadline = (Get-Date).AddSeconds($TimeoutSeconds)
    do {
        if (-not (Test-ServiceExists)) {
            return
        }

        Start-Sleep -Milliseconds 500
    } while ((Get-Date) -lt $deadline)

    throw "LanFileServer service is still being removed. Close any LanFileServer windows, wait a moment, then run uninstall again."
}

function Remove-FirewallRules {
    & netsh.exe advfirewall firewall delete rule name="LanFileServer HTTP" | Out-Null
    & netsh.exe advfirewall firewall delete rule name="LanFileServer HTTPS" | Out-Null
    & netsh.exe advfirewall firewall delete rule name="LanFileServer Discovery UDP" | Out-Null
    & netsh.exe advfirewall firewall delete rule name="LanFileServer" | Out-Null
}

Assert-Admin

$installDir = Join-Path $env:ProgramData "LanFileServer\App"

if (Test-ServiceExists) {
    Stop-ServiceForRemoval $installDir
    & sc.exe delete LanFileServer | Out-Null
    Wait-ServiceDeleted
}

Stop-InstalledProcesses $installDir

Remove-Item -LiteralPath "HKLM:\Software\Classes\*\shell\LanFileServerTempShare" -Recurse -Force -ErrorAction SilentlyContinue
Remove-Item -LiteralPath "HKLM:\Software\Classes\Directory\shell\LanFileServerTempShare" -Recurse -Force -ErrorAction SilentlyContinue
Remove-Item -LiteralPath "HKLM:\Software\Classes\Folder\shell\LanFileServerTempShare" -Recurse -Force -ErrorAction SilentlyContinue
Remove-Item -LiteralPath "HKLM:\Software\Classes\lanfileserver" -Recurse -Force -ErrorAction SilentlyContinue
Remove-FirewallRules

Write-Host "LanFileServer service, context menu, URL protocol, and firewall rules removed."
Write-Host "Config is kept at C:\ProgramData\LanFileServer\Config."
