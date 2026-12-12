$ErrorActionPreference = "Stop"
. (Join-Path $PSScriptRoot "..\installer\Recovery.ps1")

foreach ($previousDatabase in $false, $true) {
    $fixture = Join-Path ([IO.Path]::GetTempPath()) ("lfs-recovery-" + [Guid]::NewGuid().ToString("N"))
    New-Item -ItemType Directory -Path $fixture | Out-Null
    try {
        $live = Join-Path $fixture "live"
        $saved = Join-Path $fixture "saved"
        $files = @("App\example.bin", "Config\certificates\lanfileserver-selfsigned.pfx", "Config\lanfileserver.config.json")
        $db = "Config\lanfileserver.audit.db"
        if ($previousDatabase) { $files += $db }
        foreach ($dir in $live, $saved) {
            New-Item -ItemType Directory -Path "$dir\App","$dir\Config\certificates" -Force | Out-Null
        }
        foreach ($file in $files) {
            Set-Content -LiteralPath "$saved\$file" -Value "original"
            Set-Content -LiteralPath "$live\$file" -Value "changed"
        }
        Set-Content -LiteralPath "$live\$db" -Value "new"
        Set-Content -LiteralPath "$live\$db-wal" -Value "partial"
        Restore-UpdateFiles -BaseDir $live -RecoveryDir $saved -AppFiles @("example.bin")
        foreach ($file in $files) {
            if ((Get-Content -LiteralPath "$live\$file") -ne "original") { throw "Recovery failed for $file" }
        }
        if ((Test-Path -LiteralPath "$live\$db") -ne $previousDatabase -or (Test-Path -LiteralPath "$live\$db-wal")) {
            throw "Unexpected database files after recovery."
        }
    } finally {
        if ((Split-Path -Parent (Resolve-Path -LiteralPath $fixture).Path) -eq [IO.Path]::GetTempPath().TrimEnd('\','/')) {
            Remove-Item -LiteralPath $fixture -Recurse -Force
        }
    }
}
