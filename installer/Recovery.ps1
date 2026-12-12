function Copy-CheckedFile([string]$From, [string]$To) {
    $hash = (Get-FileHash -LiteralPath $From).Hash
    Copy-Item -LiteralPath $From -Destination $To -Force -ErrorAction Stop
    if ($hash -ne (Get-FileHash -LiteralPath $To).Hash) { throw "Copy verification failed: $To" }
}

# Call only with the service stopped and a verified snapshot of this instance.
function Restore-UpdateFiles([string]$BaseDir, [string]$RecoveryDir, [string[]]$AppFiles) {
    foreach ($name in $AppFiles) {
        Copy-CheckedFile "$RecoveryDir\App\$name" "$BaseDir\App\$name"
    }
    $cert = "Config\certificates\lanfileserver-selfsigned.pfx"
    Copy-CheckedFile "$RecoveryDir\$cert" "$BaseDir\$cert"
    # Keep failed outputs for diagnosis; a pre-SQLite snapshot must not inherit the new database.
    foreach ($name in @("lanfileserver.config.json", "lanfileserver.config.json.bak", "lanfileserver.config.json.tmp",
        "lanfileserver.audit.db", "lanfileserver.audit.db-journal", "lanfileserver.audit.db-wal", "lanfileserver.audit.db-shm")) {
        $active = Join-Path $BaseDir "Config\$name"
        $saved = Join-Path $RecoveryDir "Config\$name"
        if (Test-Path -LiteralPath $active -PathType Leaf) {
            Move-Item -LiteralPath $active -Destination "$RecoveryDir\failed-$name" -ErrorAction Stop
        }
        if (Test-Path -LiteralPath $saved -PathType Leaf) {
            Copy-CheckedFile $saved $active
        }
    }
}
