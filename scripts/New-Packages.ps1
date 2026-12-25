param(
    [string]$Configuration = "Release",
    [string]$Runtime = "win-x64",
    [string]$InstallZip,
    [string]$DevZip
)

$ErrorActionPreference = "Stop"

$repoRoot = Split-Path -Parent (Split-Path -Parent $PSCommandPath)
$packageRoot = Join-Path ([IO.Path]::GetTempPath()) ("LanFileServer-package-" + [Guid]::NewGuid().ToString("N"))
$publishDir = Join-Path $packageRoot "publish"
$installStage = Join-Path $packageRoot "install"
$devStage = Join-Path $packageRoot "dev"

if (-not $InstallZip) {
    $InstallZip = Join-Path $repoRoot "LanFileServer-Install.zip"
}

if (-not $DevZip) {
    $DevZip = Join-Path $repoRoot "LanFileServer-Dev.zip"
}

function Step($name) {
    Write-Host ""
    Write-Host "==> $name"
}

function Assert-Tool($name) {
    if (-not (Get-Command $name -ErrorAction SilentlyContinue)) {
        throw "Required tool not found: $name"
    }
}

function Copy-RequiredItem {
    param(
        [string]$Source,
        [string]$Destination
    )

    if (-not (Test-Path -LiteralPath $Source)) {
        throw "Required package item is missing: $Source"
    }

    Copy-Item -LiteralPath $Source -Destination $Destination -Recurse -Force
}

function Copy-OptionalItem {
    param(
        [string]$Source,
        [string]$Destination
    )

    if (Test-Path -LiteralPath $Source) {
        Copy-Item -LiteralPath $Source -Destination $Destination -Recurse -Force
    }
}

function Get-ZipEntryNames {
    param($Archive)

    return $Archive.Entries.FullName | ForEach-Object { $_.Replace("\", "/") }
}

Assert-Tool "dotnet"

try {
    New-Item -ItemType Directory -Path $packageRoot | Out-Null
    $created = $true
    New-Item -ItemType Directory -Path $installStage -Force | Out-Null
    New-Item -ItemType Directory -Path $devStage -Force | Out-Null

    Step "Publish self-contained app"
    & (Join-Path $repoRoot "installer\Publish-Windows.ps1") `
        -Configuration $Configuration `
        -Runtime $Runtime `
        -OutputDir $publishDir

    if ($LASTEXITCODE -ne 0) {
        throw "Publish failed with exit code $LASTEXITCODE"
    }

    if (-not (Test-Path -LiteralPath (Join-Path $publishDir "LanFileServer.exe"))) {
        throw "Publish output is missing LanFileServer.exe."
    }

    Step "Create install package"
    if ($Runtime -eq "win-x64" -and $env:OS -eq "Windows_NT") {
        & (Join-Path $publishDir "LanFileServer.exe") --check-storage
        if ($LASTEXITCODE -ne 0) { throw "Published SQLite smoke test failed." }
    }
    New-Item -ItemType Directory -Path (Join-Path $installStage "App") -Force | Out-Null
    Copy-Item -Path (Join-Path $publishDir "*") -Destination (Join-Path $installStage "App") -Recurse -Force
    Copy-RequiredItem (Join-Path $repoRoot "installer") (Join-Path $installStage "installer")
    Copy-RequiredItem (Join-Path $repoRoot "LanFileServer.Setup.cmd") $installStage
    Copy-RequiredItem (Join-Path $repoRoot "LanFileServer.Update.cmd") $installStage
    Copy-RequiredItem (Join-Path $repoRoot "LanFileServer.Uninstall.cmd") $installStage
    Copy-RequiredItem (Join-Path $repoRoot "README.md") $installStage
    Copy-RequiredItem (Join-Path $repoRoot "LICENSE") $installStage
    Copy-RequiredItem (Join-Path $repoRoot "CHANGELOG.md") $installStage
    New-Item -ItemType Directory -Path (Join-Path $installStage "docs") -Force | Out-Null
    Copy-RequiredItem (Join-Path $repoRoot "docs\PUBLIC_DEPLOYMENT.md") (Join-Path $installStage "docs")
    Copy-RequiredItem (Join-Path $repoRoot "docs\MAINTENANCE.md") (Join-Path $installStage "docs")
    Copy-RequiredItem (Join-Path $repoRoot "docs\PORTABLE_SERVER.md") (Join-Path $installStage "docs")
    Copy-RequiredItem (Join-Path $repoRoot "docs\MEDIA.md") (Join-Path $installStage "docs")
    Compress-Archive -Path (Join-Path $installStage "*") -DestinationPath $InstallZip -Force

    Step "Create development package"
    $devRootFiles = @(
        ".editorconfig",
        ".gitattributes",
        ".gitignore",
        ".dockerignore",
        "appsettings.Development.json",
        "appsettings.json",
        "AccessPolicy.cs",
        "DownloadApprovals.cs",
        "EnterpriseIdentity.cs",
        "AppPaths.cs",
        "AuditLogStore.cs",
        "CertificateHelpers.cs",
        "CHANGELOG.md",
        "DesktopLauncher.cs",
        "DeploymentSecurity.cs",
        "DiscoveryBroadcastService.cs",
        "FileAccessHelpers.cs",
        "HtmlPages.cs",
        "LanFileServer.Check.cmd",
        "LanFileServer.csproj",
        "LanFileServer.Package.cmd",
        "LanFileServer.Publish.cmd",
        "LanFileServer.Setup.cmd",
        "LanFileServer.Update.cmd",
        "LanFileServer.Uninstall.cmd",
        "LanFileServerEndpoints.cs",
        "LanFileServerStartup.cs",
        "LocalSecretProtector.cs",
        "ManualPairing.cs",
        "VersionUpdates.cs",
        "Models.cs",
        "PreviewHelpers.cs",
        "Program.cs",
        "QrCodeHelpers.cs",
        "README.md",
        "ReverseProxyConfigGenerator.cs",
        "ResumableUploads.cs",
        "TransferMonitor.cs",
        "TransferHistory.cs",
        "GuestPickup.cs",
        "GuestRadio.cs",
        "LICENSE",
        "StorageCapacity.cs",
        "SecurityHelpers.cs",
        "ServerEventHub.cs",
        "ServerStore.cs",
        "SharedRootSafety.cs",
        "SharedRootWatcherService.cs",
        "WindowsIntegration.cs",
        "ZipDownload.cs"
    )

    foreach ($file in $devRootFiles) {
        Copy-RequiredItem (Join-Path $repoRoot $file) $devStage
    }

    foreach ($directory in @(".github", "docs", "installer", "Properties", "scripts")) {
        Copy-OptionalItem (Join-Path $repoRoot $directory) (Join-Path $devStage $directory)
    }

    $portableFiles = @(
        "src/LanFileServer.Server/LanFileServer.Server.csproj",
        "src/LanFileServer.Server/Program.cs",
        "src/LanFileServer.Server/PortableState.cs",
        "docker/Dockerfile",
        "docker/compose.yaml"
    )
    foreach ($relative in $portableFiles) {
        $target = Join-Path $devStage $relative
        New-Item -ItemType Directory -Path (Split-Path -Parent $target) -Force | Out-Null
        Copy-RequiredItem (Join-Path $repoRoot $relative) $target
    }

    $testStage = Join-Path $devStage "LanFileServer.Tests"
    New-Item -ItemType Directory -Path $testStage -Force | Out-Null
    Copy-RequiredItem (Join-Path $repoRoot "LanFileServer.Tests\LanFileServer.Tests.csproj") $testStage
    Copy-RequiredItem (Join-Path $repoRoot "LanFileServer.Tests\CoreBehaviorTests.cs") $testStage
    Copy-RequiredItem (Join-Path $repoRoot "LanFileServer.Tests\TransferTests.cs") $testStage
    Copy-RequiredItem (Join-Path $repoRoot "LanFileServer.Tests\MediaTests.cs") $testStage
    Copy-RequiredItem (Join-Path $repoRoot "LanFileServer.Tests\ManualPairingTests.cs") $testStage
    Copy-RequiredItem (Join-Path $repoRoot "LanFileServer.Tests\VersionUpdateTests.cs") $testStage

    Compress-Archive -Path (Join-Path $devStage "*") -DestinationPath $DevZip -Force

    Step "Verify packages"
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $installArchive = [IO.Compression.ZipFile]::OpenRead((Resolve-Path -LiteralPath $InstallZip).Path)
    $devArchive = [IO.Compression.ZipFile]::OpenRead((Resolve-Path -LiteralPath $DevZip).Path)
    try {
        $installEntries = Get-ZipEntryNames $installArchive
        $devEntries = Get-ZipEntryNames $devArchive

        foreach ($item in @("App/LanFileServer.exe", "LanFileServer.Update.cmd", "installer/Update-LanFileServer.ps1", "installer/Recovery.ps1", "docs/MAINTENANCE.md", "LICENSE")) {
            if ($installEntries -notcontains $item) {
                throw "Install package is missing $item"
            }
        }

        if (-not ($devEntries -contains "scripts/New-Packages.ps1")) {
            throw "Development package is missing scripts/New-Packages.ps1"
        }
        foreach ($requiredSource in $devRootFiles + $portableFiles + @("LanFileServer.Tests/VersionUpdateTests.cs", "LanFileServer.Tests/ManualPairingTests.cs", "LanFileServer.Tests/TransferTests.cs", "LanFileServer.Tests/MediaTests.cs", "LanFileServer.Tests/CoreBehaviorTests.cs", "docs/MEDIA.md", "docs/PUBLIC_DEPLOYMENT.md", "docs/PORTABLE_SERVER.md", ".github/workflows/ci.yml")) {
            if (-not ($devEntries -contains $requiredSource)) {
                throw "Development package is missing $requiredSource"
            }
        }

        $devExeCount = ($devEntries | Where-Object { $_ -like "*.exe" } | Measure-Object).Count
        $devBuildOutputCount = ($devEntries | Where-Object {
                $_ -like "*/bin/*" -or
                $_ -like "*/obj/*" -or
                $_ -like "publish/*"
            } | Measure-Object).Count

        if ($devExeCount -gt 0 -or $devBuildOutputCount -gt 0) {
            throw "Development package contains build output or executables."
        }

        Write-Host ""
        Write-Host "Install package: $InstallZip"
        Write-Host "Development package: $DevZip"
    }
    finally {
        $installArchive.Dispose()
        $devArchive.Dispose()
    }
}
finally {
    if ($created -and ([IO.Path]::GetDirectoryName([IO.Path]::GetFullPath($packageRoot)) -eq [IO.Path]::GetTempPath().TrimEnd('\', '/'))) {
        Remove-Item -LiteralPath $packageRoot -Recurse -Force
    }
}
