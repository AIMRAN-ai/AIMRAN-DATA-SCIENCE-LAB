# Offline rejection tests. No package is downloaded or installed.
$ErrorActionPreference = 'Stop'
$lab = Join-Path $env:LOCALAPPDATA 'Aimran Lab\Runtimes'
$create = Join-Path (Split-Path $PSScriptRoot) 'scripts\New-LabProfile.ps1'
$case = 'reject-' + [guid]::NewGuid().ToString('N')
$inputDir = Join-Path $lab "validation\$case"
New-Item -ItemType Directory -Path $inputDir | Out-Null
foreach ($bad in '--index-url https://example.invalid','-r other.txt','demo @ file:///C:/demo.whl','demo>=1','demo==1 --no-deps') {
    $file = Join-Path $inputDir 'invalid.txt'
    Set-Content -LiteralPath $file -Value $bad
    try {
        & $create -Name $case -Requirements $file
        throw 'Accepted invalid package specification'
    } catch {
        if ($_.Exception.Message -notlike 'Use one package==version*') { throw }
    }
}
if (Test-Path "$lab\profiles\$case") { throw 'Created profile for invalid input' }
$existing = Get-ChildItem -Directory "$lab\profiles" | Where-Object {Test-Path "$_\READY"} | Select-Object -First 1
if (!$existing) {throw 'Expected at least one ready profile'}
$before = (Get-FileHash "$existing\requirements.lock").Hash
try {
    & $create -Name $existing.Name -Package 'packaging==25.0'
    throw 'Accepted an existing profile'
} catch {
    if ($_.Exception.Message -notlike 'Profile exists.*') {throw}
}
if ((Get-FileHash "$existing\requirements.lock").Hash -ne $before) { throw 'A lock changed' }
'Rejected nested files, index overrides, direct references, unpinned input, extra flags and replacement of a ready environment'
