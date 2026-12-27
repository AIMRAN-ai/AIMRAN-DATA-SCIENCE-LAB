# Read-only checks for a provisioned Windows installation. Run after desktop startup.
[CmdletBinding()]
param([switch]$SkipHealth)
$ErrorActionPreference = 'Stop'
$root = Join-Path $env:LOCALAPPDATA 'Aimran Lab\Runtimes'
$manifest = Get-Content -LiteralPath "$root\engines\engines.json" -Raw | ConvertFrom-Json
$isolated = Test-Path "$root\engines\.isolated"
$sandbox = Join-Path (Split-Path $PSScriptRoot) 'sandbox'
$failures = @()
$envs = @('platform','ai','profiles\ai-tensorflow','profiles\ai-torch','profiles\ai-analytics','profiles\ai-tracking','profiles\ai-profiling')
if ($isolated) {
    foreach ($profile in Get-ChildItem "$root\profiles" -Directory) {
        $key = "profiles\$($profile.Name)"
        if ($key -notin $envs -and (Test-Path -LiteralPath "$profile\READY")) { $envs += $key }
    }
}
foreach ($envName in $envs) {
    try {
        $dir = Join-Path $root $envName
        if ($envName.StartsWith('profiles')) {
            $digest = Get-Content -LiteralPath "$dir\READY"
            if ($digest -ne (Get-FileHash -LiteralPath "$dir\requirements.lock").Hash) {
                throw 'Lock file has changed'
            }
        }
        $python = Join-Path $dir 'Scripts\python.exe'
        if (!(Test-Path -LiteralPath $python -PathType Leaf)) { throw 'Missing Python executable' }
        if ($isolated) {
            $id = switch ($envName) {
                'ai' { 'python' }
                'platform' { 'platform' }
                default { 'profile-' + (Split-Path $envName -Leaf) }
            }
            & "$sandbox\Test-LabPackages.ps1" -Id $id
            continue
        }
        & "$root\tools\uv.exe" --no-config --offline pip check --python $python
        if ($LASTEXITCODE) { throw 'Package check failed' }
    } catch { $failures += "$envName - $($_.Exception.Message)" }
}
foreach ($id in 'python','rust','r') {
    try {
        $engine = @($manifest.engines | Where-Object id -eq $id)
        if ($engine.Count -ne 1) { throw 'Expected one manifest entry' }
        $entry = $engine[0]
        if (!(Test-Path -LiteralPath $entry.executable -PathType Leaf)) { throw 'Missing executable' }
        if ($isolated -and $entry.executable -ne "$root\tools\worker\LabBroker.exe") { throw 'Not brokered' }
        if (!$SkipHealth) {
            if ($isolated) {
                $listener = Get-NetTCPConnection -State Listen -LocalAddress 127.0.0.1 -LocalPort $entry.defaultPort
                if ((Get-Process -Id $listener.OwningProcess).Path -ne $entry.executable) { throw 'Unexpected listener' }
            }
            $url = "http://127.0.0.1:$([int]$entry.defaultPort)/health"
            $report = Invoke-RestMethod -Uri $url -TimeoutSec 10 -MaximumRedirection 0
            if ($report.status -notcontains 'healthy') { throw 'Unhealthy response' }
            Write-Output "$id healthy on port $($entry.defaultPort)"
        }
    } catch { $failures += "$id - $($_.Exception.Message)" }
}
if ($failures.Count) { throw ($failures -join [Environment]::NewLine) }
