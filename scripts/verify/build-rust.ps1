param(
    [switch]$Clean,
    [switch]$Release
)
# Rust engine build. -Clean first wipes target/ so a corrupt incremental
# artifact (observed: E0786 "invalid metadata" for rayon/sharded_slab) cannot
# poison the shipped binary. The real cargo exit code is asserted.
. (Join-Path $PSScriptRoot 'common.ps1')

Write-Section 'Rust engine build (aimran-resource-engine)'
if ($Clean) {
    Invoke-Checked -File 'cargo' -Arguments @('clean') -WorkingDirectory $RustDir
}
$buildArgs = @('build')
if ($Release) { $buildArgs += '--release' }
Invoke-Checked -File 'cargo' -Arguments $buildArgs -WorkingDirectory $RustDir
Write-Host ''
Write-Host 'Rust build PASSED (real exit 0).'
