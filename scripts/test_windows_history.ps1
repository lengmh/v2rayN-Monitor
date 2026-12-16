#Requires -Version 7.4
# Build the committed source in isolation. Never accept an existing data directory.
param([ValidateRange(1, 20)][int]$Rounds = 1)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
if (-not $IsWindows -or [Runtime.InteropServices.RuntimeInformation]::OSArchitecture -ne 'X64') {
    throw 'Run this check on Windows x64.'
}

$repo = Split-Path -Parent $PSScriptRoot
$revision = git -C $repo rev-parse --verify HEAD
$work = [IO.Directory]::CreateTempSubdirectory('monitor-check-')
$summary = [Collections.Generic.List[string]]::new()
$summary.Add("Synthetic Windows x64 history check, commit $revision, rounds $Rounds")
Write-Host $summary[0]

function Save-Measurements([string]$Line) {
    Write-Host $Line
    if ($Line -match '^(Synthetic tray ready |PASS: (synthetic Windows tray |concurrent |rust[-a-z]* cancelled a live worker ))') {
        $summary.Add($Line)
    }
}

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

    & ./tray/Tray.Smoke.exe --background --rust-history | ForEach-Object { Save-Measurements $_ }
    if ($summary.Count -ne 3) { throw 'Missing tray startup or shutdown result.' }
    for ($i = 1; $i -le $Rounds; $i++) {
        $summary.Add("Synthetic load round $i")
        $before = $summary.Count
        dotnet run --no-build --project tests/History.Parity -c Release -- $reader --load |
            ForEach-Object { Save-Measurements $_ }
        # Four concurrent histories and three live cancellation/restart checks.
        if ($summary.Count -ne $before + 7) { throw "Incomplete load round $i." }
    }
}
finally {
    Pop-Location
    Remove-Item -LiteralPath $work.FullName -Recurse -Force
}

$out = [IO.Directory]::CreateDirectory((Join-Path $repo 'artifacts/history-acceptance'))
$file = Join-Path $out.FullName "$($revision.Substring(0, 8))-$([guid]::NewGuid().ToString('N').Substring(0, 8)).txt"
$summary.Add('PASS: all synthetic checks completed.')
Set-Content -LiteralPath $file -Value $summary -Encoding utf8
Write-Host "Saved synthetic summary to $file"
