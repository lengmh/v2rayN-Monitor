#Requires -Version 7.4
# Build the committed source in isolation. Never accept an existing data directory.
param(
    [ValidateRange(1, 20)][int]$Rounds = 1,
    [switch]$Extended,
    [ValidateRange(12, 43200)][int]$SteadySeconds = $(if ($Extended) { 300 } else { 75 })
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
if (-not $IsWindows -or [Runtime.InteropServices.RuntimeInformation]::OSArchitecture -ne 'X64') {
    throw 'Run this check on Windows x64.'
}

$repo = Split-Path -Parent $PSScriptRoot
$revision = git -C $repo rev-parse --verify HEAD
$dashboardRounds = if ($Extended) { 8 } else { 2 }
$replay = if ($Extended) { '--endurance' } else { '--resilience' }
$browser = @(
    "${env:ProgramFiles(x86)}\Microsoft\Edge\Application\msedge.exe"
    "$env:ProgramFiles\Microsoft\Edge\Application\msedge.exe"
    "$env:ProgramFiles\Google\Chrome\Application\chrome.exe"
    "$env:LOCALAPPDATA\Google\Chrome\Application\chrome.exe"
) | Where-Object { Test-Path -LiteralPath $_ -PathType Leaf } | Select-Object -First 1
if (-not $browser) { throw 'An installed Microsoft Edge or Chrome is required for the isolated browser check.' }
foreach ($tool in 'node', 'npm.cmd', 'dotnet', 'cargo') {
    if (-not (Get-Command $tool -CommandType Application -ErrorAction SilentlyContinue)) { throw "Missing build tool $tool." }
}
$drive = [IO.DriveInfo]::new([IO.Path]::GetPathRoot([IO.Path]::GetTempPath()))
if ($Extended -and $drive.AvailableFreeSpace -lt 5GB) { throw 'Keep at least 5 GiB available on the temporary drive for the full check.' }
$out = [IO.Directory]::CreateDirectory((Join-Path $repo 'artifacts/history-acceptance'))
$file = Join-Path $out.FullName "$($revision.Substring(0, 8))-$([guid]::NewGuid().ToString('N').Substring(0, 8)).txt"
$summary = [Collections.Generic.List[string]]::new()
$summary.Add("Synthetic Windows x64 history check, commit $revision, rounds $Rounds, extended $Extended")
Write-Host $summary[0]

function Save-Measurements([string]$Line) {
    Write-Host $Line
    if ($Line -match '^(Synthetic tray ready |PASS: (synthetic Windows tray |upgrade |concurrent |steady |write-probe |wal-probe |rust[-a-z]* cancelled a live worker |dashboard (default|rust), |crash recovery, |capacity |\d+ synthetic dates per layout, )|(inline|compact), churn=)') {
        $summary.Add($Line)
    } elseif ($Line -match '^(v2 month|raw month|empty|warm|3 invalid): p50 ') {
        $summary.Add("Synthetic history profile (ms, alloc MiB): $Line")
    }
}

$stage = 'build'
$oldTls = $env:NODE_TLS_REJECT_UNAUTHORIZED
$work = [IO.Directory]::CreateTempSubdirectory('monitor-check-')
Push-Location -LiteralPath $work.FullName
try {
    # Leave the checkout, its web dependencies and any existing publish output alone.
    git -C $repo archive --format=zip --output="$($work.FullName)/source.zip" $revision
    Expand-Archive -LiteralPath source.zip -DestinationPath .
    $stage = 'web dependencies'
    $env:NODE_TLS_REJECT_UNAUTHORIZED = '1'
    $recommended = (Get-Content -LiteralPath web/.nvmrc -Raw).Trim()
    $nodeVersion = [version](node -p 'process.versions.node')
    if ($nodeVersion.Major -ne 24 -or $nodeVersion -lt [version]'24.15.0') {
        Write-Warning "Use Node.js $recommended for this checkout. Current Node.js is $nodeVersion."
    }
    $architecture = node -p 'process.arch'
    if ($architecture -ne 'x64') { throw "This Windows test requires native x64 Node.js. Found $architecture." }
    $package = 'node_modules/@typescript/typescript-win32-x64'
    $lock = (Get-Content -LiteralPath web/package-lock.json -Raw | ConvertFrom-Json -AsHashtable).packages
    if (-not $lock[$package] -or $lock[$package].integrity -notmatch '^sha512-' -or
        $lock[$package].version -ne $lock['node_modules/typescript'].version) {
        throw 'Missing or inconsistent Windows TypeScript package in the committed lockfile.'
    }
    # npm can complete successfully after skipping a failed optional download.
    # Keep npm's lockfile integrity checks and retry only in disposable storage.
    $ciArgs = @('--prefix', 'web', 'ci', '--include=optional', '--strict-ssl=true', '--no-audit', '--no-fund')
    npm.cmd @ciArgs
    $compiler = "web/$package/lib/tsc.exe"
    if (-not (Test-Path -LiteralPath $compiler -PathType Leaf)) {
        Write-Warning 'Native TypeScript compiler missing. Retrying once with a fresh npm cache.'
        $cache = Join-Path $work.FullName 'npm-retry'
        npm.cmd cache add "@typescript/typescript-win32-x64@$($lock[$package].version)" --cache $cache --strict-ssl=true
        npm.cmd @ciArgs --prefer-offline --cache $cache
    }
    if (-not (Test-Path -LiteralPath $compiler -PathType Leaf) -or
        (Get-Content -LiteralPath "web/$package/package.json" -Raw | ConvertFrom-Json).version -ne $lock[$package].version) {
        throw "Cannot restore locked @typescript/typescript-win32-x64 $($lock[$package].version). Check npm registry access."
    }
    $stage = 'build'
    npm.cmd --prefix web run build
    cargo build --locked --release --manifest-path rust/history/Cargo.toml --target-dir target
    $reader = (Resolve-Path target/release/monitor-history.exe).Path
    dotnet publish tests/Tray.Smoke -c Release -r win-x64 --self-contained true --disable-build-servers "-p:RustHistoryReader=$reader" -o tray
    if ((Get-FileHash tray/history/monitor-history.exe).Hash -ne (Get-FileHash $reader).Hash) {
        throw 'Packaged history reader mismatch.'
    }
    if ($env:GITHUB_ACTIONS -eq 'true') {
        $stage = 'reader notices'
        python tests/test_prepare_release.py
        python scripts/prepare_history_notices.py tray --source-archive source.zip
        if (-not (Test-Path -LiteralPath tray/history/THIRD-PARTY-NOTICES.json -PathType Leaf)) {
            throw 'Missing reader notices.'
        }
        $stage = 'build'
    }
    dotnet build tests/History.Parity -c Release --disable-build-servers

    $stage = 'tray'
    Write-Host 'Checking tray startup, session reuse and 60-second idle exit...'
    & ./tray/Tray.Smoke.exe --background --rust-history | ForEach-Object { Save-Measurements $_ }
    if ($summary.Count -ne 3) { throw 'Missing tray startup or shutdown result.' }

    $stage = 'browser'
    Write-Host "Checking both dashboard modes, $dashboardRounds rounds each..."
    node web/tests/dashboard-profile.mjs $dashboardRounds $reader --summary $browser |
        ForEach-Object { Save-Measurements $_ }
    if ($summary.Count -ne 5) { throw 'Missing dashboard comparison.' }

    if ($Extended) {
        $stage = 'history query profile'
        Write-Host 'Checking 45-day synthetic history with and without daily summaries...'
        $before = $summary.Count
        dotnet run --no-build --project tests/History.Parity -c Release -- --profile |
            ForEach-Object { Save-Measurements $_ }
        if ($summary.Count -ne $before + 5) { throw 'Incomplete history query profile.' }
    }

    $stage = 'upgrade and rollback'
    # Only read the original checkout. Shallow CI checkouts lack the previous
    # release, so resolve its public tag in disposable storage and pin the SHA.
    $baseline = 'ec6babc22db160c905bebe9321a58e54712df717'
    $source = $repo
    try {
        git -C $repo rev-parse --verify --quiet "${baseline}^{commit}" | Out-Null
    }
    catch {
        $source = Join-Path $work.FullName 'previous.git'
        git init --bare --quiet $source
        git -C $source fetch --quiet --no-tags --depth=1 https://github.com/lengmh/v2rayN-Monitor.git refs/tags/v0.2.1
        if ((git -C $source rev-parse 'FETCH_HEAD^{commit}') -ne $baseline) { throw 'Unexpected v0.2.1 commit.' }
    }
    Write-Host "Checking synthetic upgrade and rollback against v0.2.1 ($baseline)..."
    git -C $source archive --format=zip --output="$($work.FullName)/previous.zip" $baseline -- `
        Directory.Build.props global.json src/Core src/Server docs/proposals/scope-ledger-v2.sql docs/proposals/scope-ledger-v3.sql
    Expand-Archive -LiteralPath previous.zip -DestinationPath previous
    New-Item -ItemType Directory -Path previous/tests | Out-Null
    Copy-Item -LiteralPath tests/History.Legacy -Destination previous/tests -Recurse
    dotnet build previous/tests/History.Legacy -c Release --disable-build-servers
    $legacy = (Resolve-Path previous/tests/History.Legacy/bin/Release/net10.0/History.Legacy.dll).Path
    $before = $summary.Count
    dotnet run --no-build --project tests/History.Parity -c Release -- $reader --upgrade $legacy |
        ForEach-Object { Save-Measurements $_ }
    if ($summary.Count -ne $before + 1) { throw 'Missing upgrade result.' }

    for ($i = 1; $i -le $Rounds; $i++) {
        $stage = "concurrent round $i"
        Write-Host "Checking concurrent reads, collection and cleanup, round $i of $Rounds..."
        $summary.Add("Synthetic load round $i")
        $before = $summary.Count
        dotnet run --no-build --project tests/History.Parity -c Release -- $reader --load |
            ForEach-Object { Save-Measurements $_ }
        # Four concurrent histories and three live cancellation/restart checks.
        if ($summary.Count -ne $before + 7) { throw "Incomplete load round $i." }
    }
    $stage = 'one-second collection cadence'
    $before = $summary.Count
    dotnet run --no-build --project tests/History.Parity -c Release -- $reader --paced |
        ForEach-Object { Save-Measurements $_ }
    if ($summary.Count -ne $before + 1) { throw 'Missing one-second collection control.' }
    $stage = 'continuous history'
    $before = $summary.Count
    Write-Host "Checking one reader, one-second writes and three retention passes over $SteadySeconds seconds..."
    dotnet run --no-build --project tests/History.Parity -c Release -- $reader --steady $SteadySeconds |
        ForEach-Object { Save-Measurements $_ }
    if ($summary.Count -ne $before + 1) { throw 'Incomplete steady history run.' }
    $stage = 'synchronous write controls'
    $before = $summary.Count
    $probeSeconds = if ($Extended) { 60 } else { 12 }
    Write-Host "Comparing file flush, collector, reads and cleanup ($probeSeconds seconds each)..."
    dotnet run --no-build --project tests/History.Parity -c Release -- $reader --write-probe $probeSeconds |
        ForEach-Object { Save-Measurements $_ }
    if ($summary.Count -ne $before + 4) { throw 'Incomplete synchronous write controls.' }
    $stage = 'WAL catch-up after a pinned snapshot'
    $before = $summary.Count
    dotnet run --no-build --project tests/History.Parity -c Release -- --wal-probe |
        ForEach-Object { Save-Measurements $_ }
    if ($summary.Count -ne $before + 1) { throw 'Incomplete WAL catch-up check.' }
    $stage = 'recovery and capacity'
    Write-Host "Checking crash recovery, occupied bytes and rolling retention ($replay)..."
    $before = $summary.Count
    dotnet run --no-build --project tests/History.Parity -c Release -- $reader $replay |
        ForEach-Object { Save-Measurements $_ }
    # Crash, capacity and rolling history. Extended mode also reports four layout measurements.
    $expected = if ($Extended) { 7 } else { 3 }
    if ($summary.Count -ne $before + $expected) { throw 'Incomplete retention replay.' }
}
catch {
    $summary.Add("FAIL: $stage. Review the local console for details.")
    Set-Content -LiteralPath $file -Value $summary -Encoding utf8
    Write-Host "Saved partial synthetic summary to $file"
    throw
}
finally {
    $env:NODE_TLS_REJECT_UNAUTHORIZED = $oldTls
    Pop-Location
    Remove-Item -LiteralPath $work.FullName -Recurse -Force
}

$summary.Add('PASS: all synthetic checks completed.')
Set-Content -LiteralPath $file -Value $summary -Encoding utf8
Write-Host "Saved synthetic summary to $file"
