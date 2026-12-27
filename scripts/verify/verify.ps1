param(
    [Parameter(Position = 0)]
    [ValidateSet('g1', 'g1-release', 'rust', 'g2', 'help')]
    [string]$Gate = 'help'
)
# Dispatcher for the Foundation verification gates. Each gate delegates to a
# focused script that asserts on real exit codes (see common.ps1, spec P4).
#
# Implemented so far:
#   g1          G1  - .NET solution builds clean (Debug), with restore
#   g1-release  G1  - .NET solution builds clean (Release)
#   rust            - Rust engine builds clean from a wiped target/
#   g2          G2  - Rust engine serves /health + a real endpoint on a
#                     NON-default port (proves --port/env wiring). Python is
#                     compile-checked (py_compile); its runtime serve, like R's,
#                     is deferred to an environment with those runtimes (staged
#                     embedded Python 3.12 at g4; an R-present host / g5).
#
# Added as their workstreams land:
#   g3  web head renders shared routes and resolves IEngineManager (W4)
#   g4  published exe runs; engines auto-start from staged copies (W5)
#   g5  R absent -> app still starts and reports R unavailable (W5)
#   g6  engine tests pass; root src/ still imports (regression)
. (Join-Path $PSScriptRoot 'common.ps1')

switch ($Gate) {
    'g1' { & (Join-Path $PSScriptRoot 'build-dotnet.ps1') -Configuration Debug -Restore }
    'g1-release' { & (Join-Path $PSScriptRoot 'build-dotnet.ps1') -Configuration Release }
    'rust' { & (Join-Path $PSScriptRoot 'build-rust.ps1') -Clean -Release }
    'g2' { & (Join-Path $PSScriptRoot 'engine-serve-rust.ps1') -Clean }
    default {
        Write-Host 'AIMRAN Data Science Lab - verification harness'
        Write-Host 'Usage: verify.ps1 <gate>'
        Write-Host '  g1          .NET solution builds clean (Debug) + restore'
        Write-Host '  g1-release  .NET solution builds clean (Release)'
        Write-Host '  rust        Rust engine builds clean from wiped target/'
        Write-Host '  g2          Rust engine serves on a non-default port (--port proof)'
    }
}
