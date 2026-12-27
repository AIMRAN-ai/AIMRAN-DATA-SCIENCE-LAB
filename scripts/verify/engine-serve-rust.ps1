param(
    [int]$Port = 18200,
    [switch]$Clean
)
# G2 (Rust): prove the Rust engine reads --port and truly serves on it.
#
# Strategy (spec P4): build the binary, launch it on a NON-default port, and
# assert that BOTH /health and a real endpoint answer 2xx there. A hardcoded
# :8200 could never answer on :18200, so a green result proves the port is
# argument-driven, not baked in. The engine is always torn down in finally.
. (Join-Path $PSScriptRoot 'common.ps1')

Write-Section "G2: Rust engine serves on non-default port :$Port"

# Clear any engine left running by a previous (crashed) run so the bind is free.
Get-Process -Name 'aimran-resource-engine' -ErrorAction SilentlyContinue |
    Stop-Process -Force -ErrorAction SilentlyContinue

# 1. Build (debug is enough to prove wiring; -Clean wipes a corrupt target/).
if ($Clean) {
    Invoke-Checked -File 'cargo' -Arguments @('clean') -WorkingDirectory $RustDir
}
Invoke-Checked -File 'cargo' -Arguments @('build') -WorkingDirectory $RustDir

$exe = Join-Path $RustDir 'target\debug\aimran-resource-engine.exe'
if (-not (Test-Path -LiteralPath $exe)) {
    throw "Built binary not found: $exe"
}

$outLog = Join-Path $env:TEMP 'aimran-rust-g2-out.log'
$errLog = Join-Path $env:TEMP 'aimran-rust-g2-err.log'

$proc = $null
try {
    Write-Host "> $exe --port $Port  (background, cwd=$RustDir)"
    $proc = Start-Process -FilePath $exe -ArgumentList @('--port', "$Port") `
        -WorkingDirectory $RustDir -PassThru -NoNewWindow `
        -RedirectStandardOutput $outLog -RedirectStandardError $errLog

    # 2. Health must answer 2xx on the non-default port.
    & (Join-Path $PSScriptRoot 'engine-health.ps1') -Url "http://localhost:$Port/health" -TimeoutSeconds 30

    # 3. A real endpoint must answer too (proves the router serves, not just /health).
    $snapUrl = "http://localhost:$Port/api/resources/snapshot"
    Write-Host "> GET $snapUrl"
    $snap = Invoke-WebRequest -Uri $snapUrl -UseBasicParsing -TimeoutSec 10
    if ($snap.StatusCode -lt 200 -or $snap.StatusCode -ge 300) {
        throw "Real endpoint FAILED: $snapUrl returned $($snap.StatusCode)"
    }
    Write-Host "  2xx response: $($snap.StatusCode) ($($snap.Content.Length) bytes)"
}
catch {
    Write-Host ''
    Write-Host '--- engine stdout ---'
    if (Test-Path -LiteralPath $outLog) { Get-Content -LiteralPath $outLog | ForEach-Object { Write-Host $_ } }
    Write-Host '--- engine stderr ---'
    if (Test-Path -LiteralPath $errLog) { Get-Content -LiteralPath $errLog | ForEach-Object { Write-Host $_ } }
    throw
}
finally {
    if ($proc -and -not $proc.HasExited) {
        Write-Host "Stopping engine (PID $($proc.Id))"
        Stop-Process -Id $proc.Id -Force -ErrorAction SilentlyContinue
    }
}

Write-Host ''
Write-Host "G2 PASSED: Rust engine served /health and /api/resources/snapshot on non-default port :$Port (real exit-code proof)."
