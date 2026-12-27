# Exercise real data paths and verify denial between workers with a synthetic CSV.
[CmdletBinding()]
param([ValidateRange(0,57000)][int]$PortOffset=0)
$ErrorActionPreference='Stop'
$root=Join-Path $env:LOCALAPPDATA 'Aimran Lab\Runtimes'
$source=Join-Path $root "validation\$([guid]::NewGuid().ToString('N')).csv"
[IO.Directory]::CreateDirectory((Split-Path $source)) | Out-Null
[IO.File]::WriteAllLines($source,@('x,y','1,2','2,3','3,4'))
$ports=@{python=8100;rust=8200;r=8300}
$files=@{}
foreach($id in $ports.Keys){
    $files[$id]=& "$PSScriptRoot\Import-LabInput.ps1" -Id $id -File $source
}
foreach($id in $ports.Keys){
    $port=$ports[$id]+$PortOffset
    $listener=Get-NetTCPConnection -LocalAddress 127.0.0.1 -LocalPort $port -State Listen
    if((Get-Process -Id $listener.OwningProcess).Path -ne "$root\tools\worker\LabBroker.exe"){throw "Wrong process on port $port"}
    $url="http://127.0.0.1:$port"
    $route=if($id -eq 'rust'){'/api/io/parse-csv'}else{'/api/profiling/profile'}
    foreach($owner in $ports.Keys){
        $payload=if($id -eq 'rust'){@{file_path=$files[$owner];max_rows=0}}else{@{dataset_path=$files[$owner]}}
        $response=Invoke-WebRequest "$url$route" -ContentType application/json -Method Post -Body ($payload|ConvertTo-Json) -SkipHttpErrorCheck -TimeoutSec 100
        if($owner -ne $id){
            if($response.StatusCode -ne 400){throw "$id expected refusal for $owner data, got $($response.StatusCode)"}
        }else{
            if($response.StatusCode -ne 200){throw "$id failed to process its own dataset ($($response.StatusCode))"}
            $report=$response.Content | ConvertFrom-Json
            $rows=if($id -eq 'rust'){$report.total_row_count}else{$report.row_count}
            if($rows -ne 3){throw "$id unexpected row count $rows"}
        }
    }
    $denied=Invoke-WebRequest "$url/api/code/execute" -Method Post -Body '{}' -ContentType application/json -SkipHttpErrorCheck
    if($denied.StatusCode -ne 403){throw "$id code execution route open"}
    $denied=Invoke-WebRequest "$url/health" -Headers @{Origin='https://example.invalid'} -SkipHttpErrorCheck
    if($denied.StatusCode -ne 403){throw "$id unexpected cross-origin access"}
    if((Invoke-RestMethod "$url/health" -TimeoutSec 20).status -notcontains 'healthy'){throw "$id failed after denied requests"}
    "$id processed 3 rows, refused both other files, blocked code and origin requests, remained healthy"
}
