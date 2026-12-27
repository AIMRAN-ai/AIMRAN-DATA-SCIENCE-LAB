# Exercise native extensions and startup compatibility in the installed optional stacks.
[CmdletBinding()]
param([ValidateSet('analytics','tracking','torch','tensorflow','profiling')][string[]]$Group =
    @('analytics','tracking','torch','tensorflow','profiling'))
$ErrorActionPreference = 'Stop'
$cases = @{
    analytics = 'import polars as pl; assert pl.Series([2,3]).sum() == 5'
    tracking = 'import optuna; print(optuna.__version__)'
    torch = 'import torch; assert torch.tensor([2,3]).sum().item() == 5'
    tensorflow = 'import tensorflow as tf; assert tf.reduce_sum([2,3]).numpy() == 5'
    profiling = 'import ydata_profiling as y; import pandas as pd; report=y.ProfileReport(pd.DataFrame({"x":[1,2,3]}),minimal=True,progress_bar=False,pool_size=1); assert report.get_description().table["n"] == 3'
}
$failed = @()
foreach ($name in $Group) {
    try {
        & "$PSScriptRoot\Invoke-LabProfile.ps1" -Name "ai-$name" -Code $cases[$name]
        "$name passed"
    } catch {
        $failed += $name
        Write-Warning $_.Exception.Message
    }
}
if ($failed.Count) { throw "Failed framework checks: $failed" }
