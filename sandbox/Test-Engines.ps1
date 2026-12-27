param([Parameter(Mandatory)][ValidatePattern('^[0-9a-f]{32}$')][string]$Version)
$ErrorActionPreference='Stop'
$lab=Join-Path $env:LOCALAPPDATA 'Aimran Lab\Runtimes'
$bin=Join-Path $lab 'tools\worker'
$box=Join-Path $bin 'LabBox.exe'

$stage=Join-Path $lab "engines\versions\$Version"
$broker=Join-Path $bin 'LabBroker.exe'
$children=@{}
try {
    $pending=@{python=48100;rust=48200;r=48300}
    foreach($id in @($pending.Keys)){
        $port=$pending[$id]
        if(Get-NetTCPConnection -State Listen -LocalPort $port -ErrorAction SilentlyContinue){throw "Test port $port in use"}
        $children[$id]=Start-Process $broker -ArgumentList "$id $Version $port" -WorkingDirectory $bin -WindowStyle Hidden -RedirectStandardError "$stage/$id.err" -RedirectStandardOutput "$stage/$id.log" -PassThru
    }
    $deadline=[DateTime]::UtcNow.AddMinutes(21)
    $failures=@()
    while($pending.Count -and [DateTime]::UtcNow -lt $deadline) {
        foreach($id in @($pending.Keys)){
            if($children[$id].HasExited){
                Get-Content "$stage/$id.err" -Tail 12
                $failures+=$id
                $pending.Remove($id)
                continue
            }
            $port=$pending[$id]
            try{$r=Invoke-RestMethod "http://127.0.0.1:$port/health" -TimeoutSec 4}catch{continue}
            if($r.status -contains 'healthy'){
                if(!(Get-NetTCPConnection -LocalPort $port -OwningProcess $children[$id].Id -State Listen -ErrorAction SilentlyContinue)){throw 'Unexpected listener'}
                $pending.Remove($id)
                "$id passed"
            }
        }
        if($pending.Count){Start-Sleep 5}
    }
    if($pending.Count -or $failures.Count){throw "Failed workers: $failures $($pending.Keys)"}
    & "$PSScriptRoot\Test-EngineData.ps1" -PortOffset 40000
    Set-Content "$stage\passed" -Value (Get-FileHash "$stage\candidate.json").Hash
} finally {
    foreach($child in $children.Values){if(!$child.HasExited){$child.Kill($true);$child.WaitForExit()}}
}
