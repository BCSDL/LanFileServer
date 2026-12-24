#Requires -Version 5.1
# Local LAN upgrade only. Registration, network policy and service account stay unchanged.
param([string]$SourceDir, [switch]$Elevated, [string]$MediaDir, [string]$EncoderHash, [string]$ProbeHash)

$ErrorActionPreference = "Stop"
if ($PSVersionTable.PSEdition -ne 'Desktop') { throw "Run this updater using Windows PowerShell 5.1." }
. (Join-Path $PSScriptRoot "Recovery.ps1")
$root = Split-Path -Parent $PSScriptRoot
if (!$SourceDir) {
    $SourceDir = Join-Path $root "App"
    if (!(Test-Path -LiteralPath "$SourceDir\LanFileServer.exe")) {
        $SourceDir = Join-Path $root "publish"
    }
}
$SourceDir = (Resolve-Path -LiteralPath $SourceDir).Path
if ($MediaDir) {
    $MediaDir = (Resolve-Path -LiteralPath $MediaDir).Path
    if ($EncoderHash -notmatch '^[0-9a-f]{64}$' -or $ProbeHash -notmatch '^[0-9a-f]{64}$') {
        throw "Provide SHA256 of both trusted media tools."
    }
}
$principal = New-Object Security.Principal.WindowsPrincipal([Security.Principal.WindowsIdentity]::GetCurrent())
if (!$principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    if ($Elevated) { throw "Administrator rights required." }
    $arguments = @("-NoProfile", "-ExecutionPolicy", "Bypass", "-File", ('"' + $PSCommandPath + '"'),
        "-SourceDir", ('"' + $SourceDir + '"'), "-Elevated")
    if ($MediaDir) {
        $arguments += @("-MediaDir", ('"' + $MediaDir + '"'), "-EncoderHash", $EncoderHash, "-ProbeHash", $ProbeHash)
    }
    $child = Start-Process -FilePath "$env:SystemRoot\System32\WindowsPowerShell\v1.0\powershell.exe" -ArgumentList $arguments -Verb RunAs -WindowStyle Hidden -Wait -PassThru
    exit $child.ExitCode
}

$base = Join-Path $env:ProgramData "LanFileServer"
$app = Join-Path $base "App"
$config = Join-Path $base "Config"
$json = Join-Path $config "lanfileserver.config.json"
$backup = Join-Path $env:ProgramData ("LanFileServer-Recovery-" + (Get-Date -Format "yyyyMMdd-HHmmss") + "-" + [Guid]::NewGuid().ToString("N").Substring(0,8))
$exe = Join-Path $app "LanFileServer.exe"

function Backup-Tree([string]$Name) {
    $dir = Join-Path $base $Name
    Copy-Item -LiteralPath $dir -Destination $backup -Recurse -Force
    foreach ($file in (Get-ChildItem -LiteralPath $dir -File -Force -Recurse)) {
        $copy = $backup + $file.FullName.Substring($base.Length)
        if ((Get-FileHash -LiteralPath $file.FullName).Hash -ne (Get-FileHash -LiteralPath $copy).Hash) {
            throw "Invalid recovery copy: $copy"
        }
    }
}

function Stop-Instance {
    $service = Get-Service -Name LanFileServer
    try {
        if ($service.Status -ne 'Stopped') {
            $service.Stop()
            $service.WaitForStatus('Stopped', [TimeSpan]::FromSeconds(30))
        }
    } finally { $service.Dispose() }
}

function Read-Device {
    Invoke-RestMethod -Uri "http://127.0.0.1:$port/api/device" -TimeoutSec 3 -MaximumRedirection 0
}

function Wait-Device {
    for ($i = 0; $i -lt 20; $i++) {
        try {
            $info = Read-Device
            if ($info.deviceId -eq $before.deviceId -and $info.https.enabled -and
                $info.https.certificateFingerprint -ceq $before.https.certificateFingerprint) {
                return $info
            }
        } catch {}
        Start-Sleep -Seconds 1
    }
    throw "Device identity, certificate or startup check failed."
}

function Check-Install {
    $svc = Get-CimInstance Win32_Service -Filter "Name='LanFileServer'"
    if ($svc.State -ne "Running" -or $svc.PathName -notin @("$exe --service", ('"' + $exe + '" --service'))) {
        throw "Expected a running standard Windows installation. Use Setup for first install."
    }
    if ([Environment]::GetEnvironmentVariable("LANFILESERVER_CONFIG_DIR", "Machine")) {
        throw "Custom configuration directory. Use the manual upgrade procedure."
    }
    foreach ($dir in @($base, $app, $config, $SourceDir)) {
        if ((Get-Item -LiteralPath $dir -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) {
            throw "Linked program or configuration folder."
        }
    }
    foreach ($item in (Get-ChildItem -LiteralPath $app,$config -Recurse -Force)) {
        if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw "Linked installation item." }
    }
    $clients = Get-CimInstance Win32_Process -Filter "Name='LanFileServer.exe'" |
        Where-Object { $_.ExecutablePath -eq $exe -and $_.ProcessId -ne $svc.ProcessId }
    if ($clients) { throw "Close the desktop manager and share dialogs before upgrading." }
    if (!(Test-Path -LiteralPath "$config\certificates\lanfileserver-selfsigned.pfx" -PathType Leaf)) {
        throw "Missing self-signed certificate. Check the installation before upgrading."
    }
}

Check-Install
$old = Get-Content -LiteralPath $json -Raw -Encoding UTF8 | ConvertFrom-Json
$port = [int]$old.Port
$https = [int]$old.NetworkSecurity.HttpsPort
if ($old.NetworkSecurity.DeploymentMode -ne "lan" -or !$old.NetworkSecurity.EnableHttp -or
    !$old.NetworkSecurity.EnableHttps -or $old.NetworkSecurity.HttpsMode -ne "selfsigned") {
    throw "Only LAN installations with HTTP and self-signed HTTPS can use this updater."
}
$before = Read-Device
if ($before.deviceId -ne $old.ServerId -or $before.https.port -ne $https -or
    $before.https.certificateFingerprint.Length -ne 64) { throw "Unexpected device configuration." }
$files = @("LanFileServer.exe", "LanFileServer.xml", "LanFileServer.pdb")
foreach ($name in $files) {
    if (!(Test-Path -LiteralPath "$SourceDir\$name" -PathType Leaf) -or !(Test-Path -LiteralPath "$app\$name" -PathType Leaf)) {
        throw "Expected a complete self-contained Windows package: $name"
    }
}
if (!$MediaDir -and (Get-FileHash -LiteralPath "$SourceDir\LanFileServer.exe").Hash -eq (Get-FileHash -LiteralPath $exe).Hash) {
    Write-Host "Already current. Service not interrupted."
    exit 0
}
$connections = [Net.NetworkInformation.IPGlobalProperties]::GetIPGlobalProperties().GetActiveTcpConnections()
if ($connections | Where-Object { $_.LocalEndPoint.Port -in $port,$https -and $_.State -eq 'Established' -and
        ![Net.IPAddress]::IsLoopback($_.RemoteEndPoint.Address) }) {
    throw "Active network connections detected. Disconnect clients and retry."
}

# The recovery copy can contain private keys and legacy data. Never inherit public ACLs.
$acl = New-Object Security.AccessControl.DirectorySecurity
$acl.SetAccessRuleProtection($true, $false)
foreach ($sid in @("S-1-5-18", "S-1-5-32-544")) {
    $who = New-Object Security.Principal.SecurityIdentifier($sid)
    $acl.AddAccessRule((New-Object Security.AccessControl.FileSystemAccessRule($who,'FullControl','ContainerInherit,ObjectInherit','None','Allow')))
}
if (Test-Path -LiteralPath $backup) { throw "Recovery directory already exists." }
[IO.Directory]::CreateDirectory($backup, $acl) | Out-Null
if (!(Get-Acl -LiteralPath $backup).AreAccessRulesProtected) { throw "Cannot secure backup." }
Write-Host "Recovery: $backup"
New-Item -ItemType Directory -Path "$backup\Next" | Out-Null
foreach ($name in $files) { Copy-CheckedFile "$SourceDir\$name" "$backup\Next\$name" }
if ((Get-Item -LiteralPath "$backup\Next\LanFileServer.exe").VersionInfo.ProductMajorPart -lt 2) {
    throw "This package does not support storage checks. Service not interrupted."
}
& "$backup\Next\LanFileServer.exe" --check-storage
if ($LASTEXITCODE -ne 0) { throw "SQLite storage check failed. Service not interrupted." }

$changed = $false
$mediaAdded = $false
$mediaBase = Join-Path $env:ProgramFiles "LanFileServer"
$mediaTarget = Join-Path $mediaBase "Media"
try {
    if ($MediaDir) {
        if ([Environment]::GetEnvironmentVariable("LANFILESERVER_MEDIA_DIR", "Machine")) {
            throw "Existing custom media directory. Use manual update."
        }
        $hashes = @{"ffmpeg.exe"=$EncoderHash; "ffprobe.exe"=$ProbeHash}
        if (!(Test-Path -LiteralPath $mediaBase)) { New-Item -ItemType Directory -Path $mediaBase | Out-Null }
        if ((Get-Item -LiteralPath $mediaBase -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) {
            throw "Linked media parent."
        }
        if (!(Test-Path -LiteralPath $mediaTarget)) {
            $stage = Join-Path $mediaBase ("stage-" + [Guid]::NewGuid().ToString("N"))
            New-Item -ItemType Directory -Path $stage | Out-Null
            try {
                foreach ($name in $hashes.Keys) {
                    Copy-CheckedFile "$MediaDir\$name" "$stage\$name"
                    if ((Get-FileHash -LiteralPath "$stage\$name").Hash -ne $hashes[$name]) { throw "Unexpected media tool." }
                }
                Rename-Item -LiteralPath $stage -NewName "Media"
                $mediaAdded = $true
            } finally {
                if (Test-Path -LiteralPath $stage) {
                    foreach ($name in $hashes.Keys) {
                        Remove-Item -LiteralPath "$stage\$name" -Force -ErrorAction SilentlyContinue
                    }
                    [IO.Directory]::Delete($stage)
                }
            }
        }
        if ((Get-Item -LiteralPath $mediaTarget -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) { throw "Linked media folder." }
        foreach ($name in $hashes.Keys) {
            if ((Get-FileHash -LiteralPath "$mediaTarget\$name").Hash -ne $hashes[$name]) { throw "Media tools differ; not replacing them." }
        }
    }
    Stop-Instance
    Backup-Tree "App"
    Backup-Tree "Config"
    $old = Get-Content -LiteralPath "$backup\Config\lanfileserver.config.json" -Raw -Encoding UTF8 | ConvertFrom-Json
    $changed = $true
    foreach ($name in $files) { Copy-CheckedFile "$backup\Next\$name" "$app\$name" }
    Start-Service LanFileServer
    $after = Wait-Device
    if ($MediaDir -and !$after.capabilities.mediaHls) { throw "Media tools unavailable after restart." }
    $new = Get-Content -LiteralPath $json -Raw -Encoding UTF8 | ConvertFrom-Json
    if (!$after.capabilities.validatedRanges -or $after.certificateFingerprint -cne $before.https.certificateFingerprint -or
        $new.ServerId -ne $old.ServerId -or $new.AdminTokenHash -cne $old.AdminTokenHash -or
        $new.SharedRoots.Count -ne $old.SharedRoots.Count -or $new.Clients.Count -ne $old.Clients.Count -or
        $new.TempShares.Count -ne $old.TempShares.Count -or $new.AccessLogs.Count -ne 0 -or
        !(Test-Path -LiteralPath "$config\lanfileserver.audit.db" -PathType Leaf)) {
        throw "Compatibility or audit migration check failed."
    }
    foreach ($client in $old.Clients) {
        if (!($new.Clients | Where-Object { $_.ClientId -eq $client.ClientId -and $_.TokenHash -ceq $client.TokenHash -and $_.Permission -eq $client.Permission })) {
            throw "Changed pairing detected."
        }
    }
    foreach ($folder in $old.SharedRoots) {
        if (!($new.SharedRoots | Where-Object { $_.Id -eq $folder.Id -and $_.PhysicalPath -eq $folder.PhysicalPath -and $_.Permission -eq $folder.Permission })) {
            throw "Changed shared folder detected."
        }
    }
    Write-Host "Update verified. Service registration and firewall unchanged."
} catch {
    $failure = $_
    if ($changed) {
        Stop-Instance
        Restore-UpdateFiles -BaseDir $base -RecoveryDir $backup -AppFiles $files
    }
    if ($mediaAdded) {
        foreach ($name in $hashes.Keys) {
            if ((Get-FileHash -LiteralPath "$mediaTarget\$name").Hash -eq $hashes[$name]) {
                Remove-Item -LiteralPath "$mediaTarget\$name" -Force
            }
        }
        [IO.Directory]::Delete($mediaTarget)
    }
    if ((Get-Service LanFileServer).Status -eq 'Stopped') { Start-Service LanFileServer }
    Wait-Device | Out-Null
    throw "Previous service restored. Check $backup. Failure at line $($failure.InvocationInfo.ScriptLineNumber)."
}
