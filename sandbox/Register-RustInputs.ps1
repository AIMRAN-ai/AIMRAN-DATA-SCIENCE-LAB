# Run only against an independently reviewed, previously built dependency cache.
. "$PSScriptRoot\Access.ps1"
$source = Join-Path (Split-Path $PSScriptRoot) 'AIMRAN Data Science Lab\rust-engine'
$cache = "$lab\rust\target\debug"
$lock = "$lab\tools\rust-inputs.json"
if (Test-Path $lock) { throw 'A baseline is already registered' }
$fingerprint = @(Get-Item "$cache\.fingerprint\aimran-resource-engine-*\bin-aimran-resource-engine.json")
if ($fingerprint.Count -ne 1) { throw 'Expected one engine fingerprint' }
$dependencies = (Get-Content -LiteralPath $fingerprint[0].FullName -Raw | ConvertFrom-Json).deps
$direct = @($dependencies | ForEach-Object { $_[1] })
if (!$direct.Count -or ($direct | Where-Object { $_ -cnotmatch '^[a-z0-9_]+$' })) { throw 'Invalid dependency name' }
$libraries = @{}
foreach ($file in Get-ChildItem "$cache\deps" -File | Where-Object Extension -in '.rlib','.dll','.lib','.rmeta') {
    $libraries[$file.Name] = (Get-FileHash -LiteralPath $file.FullName).Hash
}
@{ 'Cargo.toml'=(Get-FileHash "$source\Cargo.toml").Hash; 'Cargo.lock'=(Get-FileHash "$source\Cargo.lock").Hash;
   libraries=$libraries; direct=$direct } | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath $lock -Encoding utf8
