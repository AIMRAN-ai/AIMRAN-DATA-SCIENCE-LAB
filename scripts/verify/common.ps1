# common.ps1 - shared helpers for the AIMRAN Data Science Lab verification harness.
# Pure ASCII. Compatible with Windows PowerShell 5.1 and PowerShell 7+.
#
# Core principle (Foundation spec P4 / section 2.7): assert on the REAL process
# exit code, never on the tail of a pipe. A masked exit code produced a false
# "[exited with code 0]" on a genuinely failed cargo build; this harness exists
# so every build/health gate reports the truth.

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

# Layout: scripts/verify/ -> scripts/ -> <repo root> -> "AIMRAN Data Science Lab"/
$script:RepoRoot    = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path
$script:SolutionDir = Join-Path $RepoRoot 'AIMRAN Data Science Lab'
$script:Slnx        = Join-Path $SolutionDir 'AIMRAN Data Science Lab.slnx'
$script:RustDir     = Join-Path $SolutionDir 'rust-engine'
$script:PyEngineDir = Join-Path $SolutionDir 'ai-engine'
$script:REngineDir  = Join-Path $SolutionDir 'r-engine'

function Write-Section {
    param([string]$Text)
    Write-Host ''
    Write-Host ('=' * 72)
    Write-Host $Text
    Write-Host ('=' * 72)
}

# Invoke-Checked: run a native command and STOP on a nonzero real exit code.
#
# The command is invoked directly with argument splatting (no shell string, no
# pipe), so $LASTEXITCODE is the tool's own status - not tee/head/Select-Object.
# That is the whole point: never let a pipeline stage overwrite the real code.
function Invoke-Checked {
    param(
        [Parameter(Mandatory = $true)][string]$File,
        [Parameter(Mandatory = $true)][string[]]$Arguments,
        [string]$WorkingDirectory = ''
    )
    $display = "$File $($Arguments -join ' ')"
    Write-Host "> $display"

    $prev = ''
    if ($WorkingDirectory -ne '') {
        $prev = (Get-Location).Path
        Set-Location -LiteralPath $WorkingDirectory
    }
    try {
        & $File @Arguments
        $code = $LASTEXITCODE
    }
    finally {
        if ($prev -ne '') { Set-Location -LiteralPath $prev }
    }

    if ($code -ne 0) {
        throw "FAILED (real exit code $code): $display"
    }
    Write-Host "  OK (exit 0): $display"
}
