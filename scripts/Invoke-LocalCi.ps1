$ErrorActionPreference = "Stop"

$repoRoot = Split-Path -Parent (Split-Path -Parent $PSCommandPath)
$project = Join-Path $repoRoot "LanFileServer.csproj"
$testProject = Join-Path $repoRoot "LanFileServer.Tests\LanFileServer.Tests.csproj"
$publishCheck = Join-Path ([IO.Path]::GetTempPath()) ("LanFileServer-publish-check-" + [Guid]::NewGuid().ToString("N"))

function Step($name) {
    Write-Host ""
    Write-Host "==> $name"
}

function Assert-Tool($name) {
    if (-not (Get-Command $name -ErrorAction SilentlyContinue)) {
        throw "Required tool not found: $name"
    }
}

function Invoke-Checked {
    param(
        [string]$FileName,
        [string[]]$Arguments
    )

    & $FileName @Arguments
    if ($LASTEXITCODE -ne 0) {
        throw "$FileName failed with exit code $LASTEXITCODE"
    }
}

function Test-PowerShellSyntax {
    param([string]$Path)

    $tokens = $null
    $errors = $null
    [System.Management.Automation.PSParser]::Tokenize((Get-Content -LiteralPath $Path -Raw), [ref]$errors) | Out-Null

    if ($errors -and $errors.Count -gt 0) {
        $messages = $errors | ForEach-Object { "$($_.Message) at line $($_.Token.StartLine)" }
        throw "PowerShell syntax error in $Path`n$($messages -join "`n")"
    }
}

Assert-Tool "dotnet"

Push-Location $repoRoot
try {
    Step "Restore"
    Invoke-Checked "dotnet" @("restore", $project)
    Invoke-Checked "dotnet" @("restore", $testProject)

    Step "Format verification"
    Invoke-Checked "dotnet" @("format", $project, "--verify-no-changes", "--verbosity", "minimal")
    Invoke-Checked "dotnet" @("format", $testProject, "--verify-no-changes", "--verbosity", "minimal")

    Step "Release build"
    Invoke-Checked "dotnet" @("build", $project, "-c", "Release", "--no-restore")

    Step "Unit tests"
    Invoke-Checked "dotnet" @("test", $testProject, "-c", "Release", "--no-restore", "--verbosity", "minimal")

    Step "Installer script syntax"
    Get-ChildItem -LiteralPath (Join-Path $repoRoot "installer") -Filter "*.ps1" |
        ForEach-Object { Test-PowerShellSyntax $_.FullName }
    Get-ChildItem -LiteralPath (Join-Path $repoRoot "scripts") -Filter "*.ps1" |
        ForEach-Object { Test-PowerShellSyntax $_.FullName }

    Step "Upgrade recovery smoke test"
    & (Join-Path $repoRoot "scripts\Test-UpdateRecovery.ps1")

    Step "Self-contained publish smoke test"
    if (Test-Path -LiteralPath $publishCheck) {
        Remove-Item -LiteralPath $publishCheck -Recurse -Force
    }

    Invoke-Checked "dotnet" @(
        "publish",
        $project,
        "-c",
        "Release",
        "-r",
        "win-x64",
        "--self-contained",
        "true",
        "-p:PublishSingleFile=true",
        "-p:IncludeNativeLibrariesForSelfExtract=true",
        "-p:EnableCompressionInSingleFile=true",
        "-o",
        $publishCheck
    )

    if (-not (Test-Path (Join-Path $publishCheck "LanFileServer.exe"))) {
        throw "Publish output is missing LanFileServer.exe"
    }

    $forbiddenOutput = @(
        ".github",
        "bin",
        "dist",
        "docs",
        "installer",
        "LanFileServer-Package",
        "LanFileServer.Tests",
        "obj",
        "publish",
        "scripts"
    )

    foreach ($name in $forbiddenOutput) {
        if (Test-Path -LiteralPath (Join-Path $publishCheck $name)) {
            throw "Publish output contains repository-only directory: $name"
        }
    }

    Write-Host ""
    Step "Published SQLite read/write smoke test"
    Invoke-Checked (Join-Path $publishCheck "LanFileServer.exe") @("--check-storage")
    Write-Host "Local CI completed successfully."
}
finally {
    if ($publishCheck -and (Test-Path -LiteralPath $publishCheck)) {
        Remove-Item -LiteralPath $publishCheck -Recurse -Force -ErrorAction SilentlyContinue
    }

    Pop-Location
}
