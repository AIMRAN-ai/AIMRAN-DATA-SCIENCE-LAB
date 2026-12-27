param(
    [ValidateSet('Debug', 'Release')]
    [string]$Configuration = 'Debug',
    [switch]$Restore
)
# G1 gate: the .NET solution builds with zero errors and a real exit code of 0.
. (Join-Path $PSScriptRoot 'common.ps1')

Write-Section "G1: .NET solution build ($Configuration)"
if ($Restore) {
    Invoke-Checked -File 'dotnet' -Arguments @('restore', $Slnx)
}
Invoke-Checked -File 'dotnet' -Arguments @('build', $Slnx, '-c', $Configuration, '--nologo')
Write-Host ''
Write-Host "G1 PASSED: solution built in $Configuration (real exit 0)."
