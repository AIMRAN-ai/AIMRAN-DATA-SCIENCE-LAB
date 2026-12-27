# Partition the AI engine's original pins. Each optional stack uses an independent interpreter.
[CmdletBinding()]
param([ValidateSet('tensorflow','torch','profiling','tracking','analytics')][string[]]$Group =
    @('tensorflow','torch','profiling','tracking','analytics'))
$ErrorActionPreference = 'Stop'
$root = Join-Path $env:LOCALAPPDATA 'Aimran Lab\Runtimes'
$source = Join-Path (Split-Path $PSScriptRoot) 'AIMRAN Data Science Lab\ai-engine\requirements.txt'
$rules = @{
    tensorflow = 'tensorflow'
    torch = 'torch|torchvision|transformers|datasets|accelerate'
    profiling = 'ydata-profiling'
    tracking = 'mlflow|optuna'
    analytics = 'onnxruntime|xgboost|lightgbm|shap|polars|dask|pyarrow'
}
$failures = @()
foreach ($name in $Group) {
    $pins = @(Get-Content $source | Where-Object { $_ -match "^($($rules[$name]))==" } | Sort-Object -Unique)
    if (!$pins.Count) { throw "No matching requirements for $name" }
    $spec = Join-Path $root "ai-$name.txt"
    $pins | Set-Content $spec -Encoding ascii
    try {
        & "$PSScriptRoot\New-LabProfile.ps1" -Name "ai-$name" -Requirements $spec
    } catch {
        $failures += $name
        Write-Warning $_.Exception.Message
    }
}
if ($failures.Count) { throw "Profiles not created: $failures" }

