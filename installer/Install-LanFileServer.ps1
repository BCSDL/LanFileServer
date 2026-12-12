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
        (Join-Path $repoRoot "publish"),
        (Join-Path $repoRoot "publish-output"),
        (Join-Path $repoRoot "dist\LanFileServer"),
        (Join-Path $repoRoot "publish-check2"),
        (Join-Path $repoRoot "publish-check"),
        (Join-Path $repoRoot "bin\Release\net10.0-windows10.0.19041.0\win-x64\publish"),
        $repoRoot
    )

    $available = @($candidates |
        Where-Object { Test-Path (Join-Path $_ "LanFileServer.exe") } |
        Sort-Object { (Get-Item (Join-Path $_ "LanFileServer.exe")).LastWriteTimeUtc } -Descending)

    if ($available.Count -gt 0) {
        return (Resolve-Path $available[0]).Path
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

function Stop-ServiceForRemoval {
    param([string]$InstallDir)

    if (-not (Test-ServiceExists)) {
        return
    }

    $state = Get-ServiceState
    if ($state -ne "STOPPED") {
        Write-Host "Stopping existing LanFileServer service..."
        & sc.exe stop LanFileServer | Out-Null
    }

    $deadline = (Get-Date).AddSeconds(12)
    do {
        Start-Sleep -Milliseconds 500
        $state = Get-ServiceState
        if ($state -eq "STOPPED") {
            return
        }
    } while ((Get-Date) -lt $deadline)

    $pid = Get-ServiceProcessId
    if ($pid -gt 0) {
        Write-Host "Force stopping old LanFileServer service process $pid..."
        Stop-Process -Id $pid -Force -ErrorAction SilentlyContinue
    }

    Stop-InstalledProcesses $InstallDir

    $deadline = (Get-Date).AddSeconds(12)
    do {
        Start-Sleep -Milliseconds 500
        $state = Get-ServiceState
        if ($state -eq "STOPPED") {
            return
        }
    } while ((Get-Date) -lt $deadline)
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

    throw "LanFileServer service is still being removed. Close any LanFileServer windows, wait a moment, then run setup again."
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

function Stop-AnyLanFileServerProcess {
    Get-Process -Name "LanFileServer" -ErrorAction SilentlyContinue |
        ForEach-Object {
            Write-Host "Stopping LanFileServer process $($_.Id)..."
            Stop-Process -Id $_.Id -Force -ErrorAction SilentlyContinue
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
        Stop-AnyLanFileServerProcess
        $output = & robocopy.exe $SourceDir $InstallDir /MIR /R:2 /W:1
        if ($LASTEXITCODE -gt 7) {
            $message = ($output | Select-Object -Last 20) -join "`n"
            throw "Failed to copy app files.`n$message"
        }
    }
}

function Get-ConfiguredNetwork {
    param([string]$ConfigDir)

    $result = [PSCustomObject]@{
        HttpPort = 5000
        HttpsPort = 5443
        EnableHttp = $true
        EnableHttps = $true
        DeploymentMode = "lan"
    }

    $configPath = Join-Path $ConfigDir "lanfileserver.config.json"
    if (Test-Path -LiteralPath $configPath) {
        try {
            $config = Get-Content -LiteralPath $configPath -Raw | ConvertFrom-Json
            if ($config.Port -and [int]$config.Port -gt 0) {
                $result.HttpPort = [int]$config.Port
            }

            if ($null -ne $config.NetworkSecurity) {
                $security = $config.NetworkSecurity
                if ($security.HttpsPort -and [int]$security.HttpsPort -gt 0) {
                    $result.HttpsPort = [int]$security.HttpsPort
                }
                if ($null -ne $security.EnableHttp) {
                    $result.EnableHttp = [bool]$security.EnableHttp
                }
                if ($null -ne $security.EnableHttps) {
                    $result.EnableHttps = [bool]$security.EnableHttps
                }
                if ([string]::Equals([string]$security.HttpsMode, "disabled", [StringComparison]::OrdinalIgnoreCase)) {
                    $result.EnableHttps = $false
                }
                if ($security.DeploymentMode) {
                    $result.DeploymentMode = [string]$security.DeploymentMode
                }
            }
        } catch {
            return $result
        }
    }

    return $result
}

function Remove-FirewallRules {
    & netsh.exe advfirewall firewall delete rule name="LanFileServer HTTP" | Out-Null
    & netsh.exe advfirewall firewall delete rule name="LanFileServer HTTPS" | Out-Null
    & netsh.exe advfirewall firewall delete rule name="LanFileServer Discovery UDP" | Out-Null
    & netsh.exe advfirewall firewall delete rule name="LanFileServer" | Out-Null
}

function Remove-RegistrationArtifacts {
    Remove-Item -LiteralPath "HKLM:\Software\Classes\*\shell\LanFileServerTempShare" -Recurse -Force -ErrorAction SilentlyContinue
    Remove-Item -LiteralPath "HKLM:\Software\Classes\Directory\shell\LanFileServerTempShare" -Recurse -Force -ErrorAction SilentlyContinue
    Remove-Item -LiteralPath "HKLM:\Software\Classes\Folder\shell\LanFileServerTempShare" -Recurse -Force -ErrorAction SilentlyContinue
    Remove-Item -LiteralPath "HKLM:\Software\Classes\lanfileserver" -Recurse -Force -ErrorAction SilentlyContinue
    Remove-FirewallRules
}

function Invoke-UninstallForUpgrade {
    param([string]$InstallDir)

    if (Test-ServiceExists) {
        Write-Host "Existing LanFileServer service detected. Removing it before installation..."
        Stop-ServiceForRemoval $InstallDir
        & sc.exe delete LanFileServer | Out-Null
        Wait-ServiceDeleted
    }

    Stop-InstalledProcesses $InstallDir
    Remove-RegistrationArtifacts
}

function Register-FirewallRules {
    param(
        [string]$Exe,
        [int]$HttpPort,
        [int]$HttpsPort,
        [bool]$EnableHttp,
        [bool]$EnableHttps,
        [string]$DeploymentMode
    )

    Remove-FirewallRules
    if ($DeploymentMode -eq "lan" -and $EnableHttp) {
        & netsh.exe advfirewall firewall add rule name="LanFileServer HTTP" dir=in action=allow program="$Exe" enable=yes profile=any protocol=TCP localport=$HttpPort remoteip=localsubnet | Out-Null
    }
    if ($DeploymentMode -eq "lan" -and $EnableHttps) {
        & netsh.exe advfirewall firewall add rule name="LanFileServer HTTPS" dir=in action=allow program="$Exe" enable=yes profile=any protocol=TCP localport=$HttpsPort remoteip=localsubnet | Out-Null
    }
    if ($DeploymentMode -eq "publicdirect" -and $EnableHttps) {
        & netsh.exe advfirewall firewall add rule name="LanFileServer HTTPS" dir=in action=allow program="$Exe" enable=yes profile=any protocol=TCP localport=$HttpsPort remoteip=any | Out-Null
    }
    & netsh.exe advfirewall firewall add rule name="LanFileServer Discovery UDP" dir=in action=allow program="$Exe" enable=yes profile=any protocol=UDP localport=50501 remoteip=localsubnet | Out-Null
}

Assert-Admin

$SourceDir = Find-SourceDir $SourceDir
$installDir = Join-Path $env:ProgramData "LanFileServer\App"
$configDir = Join-Path $env:ProgramData "LanFileServer\Config"

New-Item -ItemType Directory -Path $installDir -Force | Out-Null
New-Item -ItemType Directory -Path $configDir -Force | Out-Null

Invoke-UninstallForUpgrade $installDir
Copy-AppFiles $SourceDir $installDir

$exe = Join-Path $installDir "LanFileServer.exe"
$binPath = '"' + $exe + '" --service'
$network = Get-ConfiguredNetwork $configDir

Run-Sc create LanFileServer binPath= $binPath start= auto DisplayName= "LanFileServer"
Run-Sc description LanFileServer "LAN file access backend service"
Register-FirewallRules $exe $network.HttpPort $network.HttpsPort $network.EnableHttp $network.EnableHttps $network.DeploymentMode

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
Write-Host "Firewall mode: $($network.DeploymentMode); HTTP=$($network.EnableHttp):$($network.HttpPort), HTTPS=$($network.EnableHttps):$($network.HttpsPort), UDP 50501 local subnet only"
Write-Host "URL protocol: lanfileserver://"
