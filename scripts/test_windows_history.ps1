#Requires -Version 7.4
# Build the committed source in isolation. Never accept an existing data directory.
param([ValidateRange(1, 20)][int]$Rounds = 1, [switch]$Extended)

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
    if ($Line -match '^(Synthetic tray ready |PASS: (synthetic Windows tray |concurrent |rust[-a-z]* cancelled a live worker |dashboard (default|rust), |crash recovery, |capacity |\d+ synthetic dates per layout, )|(inline|compact), churn=)') {
        $summary.Add($Line)
    }
}

$stage = 'build'
$work = [IO.Directory]::CreateTempSubdirectory('monitor-check-')
Push-Location -LiteralPath $work.FullName
try {
    # Leave the checkout, its web dependencies and any existing publish output alone.
    git -C $repo archive --format=zip --output="$($work.FullName)/source.zip" $revision
    Expand-Archive -LiteralPath source.zip -DestinationPath .
    npm.cmd --prefix web ci --no-audit --no-fund
    npm.cmd --prefix web run build
    cargo build --locked --release --manifest-path rust/history/Cargo.toml --target-dir target
    $reader = (Resolve-Path target/release/monitor-history.exe).Path
    dotnet publish tests/Tray.Smoke -c Release -r win-x64 --self-contained true --disable-build-servers "-p:RustHistoryReader=$reader" -o tray
    if ((Get-FileHash tray/history/monitor-history.exe).Hash -ne (Get-FileHash $reader).Hash) {
        throw 'Packaged history reader mismatch.'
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
    Pop-Location
    Remove-Item -LiteralPath $work.FullName -Recurse -Force
}

$summary.Add('PASS: all synthetic checks completed.')
Set-Content -LiteralPath $file -Value $summary -Encoding utf8
Write-Host "Saved synthetic summary to $file"
