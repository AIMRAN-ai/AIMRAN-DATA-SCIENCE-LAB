# Publish a new engine snapshot without overwriting an existing engine or user manifest.
# Run in PowerShell 7 after provisioning the private runtimes.
[CmdletBinding()]
param()
$ErrorActionPreference = 'Stop'
$root = Join-Path $env:LOCALAPPDATA 'Aimran Lab\Runtimes'
$source = Join-Path (Split-Path $PSScriptRoot) 'AIMRAN Data Science Lab'
$engines = Join-Path $root 'engines'
$active = Join-Path $engines 'engines.json'
$marker = Join-Path $engines '.managed'
if ((Test-Path $active) -and !(Test-Path $marker)) { throw "Unmanaged manifest at $active" }
if (Test-Path "$engines\.isolated") {
    $sandbox = Join-Path (Split-Path $PSScriptRoot) 'sandbox'
    $version = & "$sandbox\Stage-Engines.ps1"
    & "$sandbox\Test-Engines.ps1" -Version $version
    & "$sandbox\Enable-LabIsolation.ps1" -Version $version
    return
}
$version = [guid]::NewGuid().ToString('N')
$stage = Join-Path $engines "versions\$version"
$manifest = Get-Content -Raw -LiteralPath "$source\AimranDataScienceLab.Shared\engines.json" | ConvertFrom-Json
$python = Join-Path $root 'ai\Scripts\python.exe'
if (!(Test-Path $python)) { throw 'AI Python environment is missing' }
& "$root\tools\uv.exe" pip check --python $python
if ($LASTEXITCODE) { throw 'AI environment failed dependency checks' }
New-Item -ItemType Directory -Path $stage | Out-Null
foreach ($engine in $manifest.engines) {
    $folder = Join-Path $stage $engine.id
    New-Item -ItemType Directory -Path $folder | Out-Null
    $engine.workingDirectory = $folder
    # Allow a cold import on slow disks. This deadline runs independently of UI health checks.
    $engine.startupTimeoutSeconds = @{ python = 1200; rust = 120; r = 600 }[$engine.id]
    switch ($engine.id) {
        'python' {
            $engine.executable = $python

            Copy-Item -Path "$source\ai-engine\*.py" -Destination $folder
            New-Item -ItemType Directory "$folder\routers" | Out-Null
            Copy-Item -Path "$source\ai-engine\routers\*.py" -Destination "$folder\routers"
            Push-Location $folder
            try {
                & $python -B -s -c "import os; os.environ['AIMRAN_MANAGED']='1'; import main; assert '/health' in main.app.openapi()['paths']; assert '/api/code/execute' not in main.app.openapi()['paths']"
                if ($LASTEXITCODE) { throw 'AI engine startup check failed' }
            } finally { Pop-Location }
        }
        'r' {
            $engine.executable = Join-Path $root 'R\4.6.2\bin\Rscript.exe'
            $engine.args = @('--vanilla') + $engine.args
            Copy-Item -Path "$source\r-engine\*.R" -Destination $folder
            Copy-Item -LiteralPath "$source\r-engine\R" -Recurse -Destination $folder
        }
        'rust' {
            $binary = Join-Path $root 'rust\target\debug\aimran-resource-engine.exe'
            $engine.executable = Join-Path $folder 'aimran-resource-engine.exe'
            if (Test-Path $binary) { Copy-Item -LiteralPath $binary -Destination $folder }
        }
        default { throw "Unrecognized engine $($engine.id)" }
    }
    if (!(Test-Path -LiteralPath $engine.executable)) {
        Write-Warning "$($engine.id) unavailable. Its managed executable is missing."
        if (Test-Path $active) {
            $old = (Get-Content $active -Raw | ConvertFrom-Json).engines | Where-Object id -eq $engine.id
            if ($old -and (Test-Path -LiteralPath $old.executable)) { throw 'Refusing to lose a working engine.' }
        }
    }
}
$next = Join-Path $stage 'engines.json'
$manifest | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath $next -Encoding utf8
if (!(Test-Path $marker)) { New-Item -ItemType File -Path $marker | Out-Null }
if (Test-Path $active) { [IO.File]::Replace($next, $active, "$stage\previous.json") }
else { [IO.File]::Move($next, $active) }
Write-Output "Managed manifest published at $active"
