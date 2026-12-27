param([ValidatePattern('\A[0-9a-f]{32}\z')][string]$RustBuild)
. "$PSScriptRoot\Access.ps1"
$src=Join-Path (Split-Path $PSScriptRoot) 'AIMRAN Data Science Lab'
$engines=Join-Path $lab 'engines'
$broker=Join-Path $bin 'LabBroker.exe'
if(!(Test-Path $box) -or !(Test-Path $broker)){throw 'Build the trusted launcher and broker first'}
$version=[guid]::NewGuid().ToString('N')
$stage=Join-Path $engines "versions\$version"
$spec=Get-Content -LiteralPath "$src\AimranDataScienceLab.Shared\engines.json" -Raw | ConvertFrom-Json
if(($spec.engines.id -join ',') -ne 'python,rust,r'){throw 'Unexpected engine list'}
foreach ($entry in $spec.engines){
    $id=$entry.id
    $dir=Join-Path $stage $id
    New-Item -ItemType Directory -Path $dir -Force | Out-Null
    switch ($id){
        python {
            Copy-Item "$src\ai-engine\*.py" $dir
            New-Item -ItemType Directory "$dir\routers" | Out-Null
            Copy-Item "$src\ai-engine\routers\*.py" "$dir\routers"
            Copy-Item "$PSScriptRoot\pipe_worker.py" $dir
        }
        r {
            Copy-Item "$src\r-engine\R" $dir -Recurse
            Copy-Item "$PSScriptRoot\pipe_worker.R" $dir
        }
        rust {
            if ($RustBuild) {
                # Treat the compiler output as untrusted. Never execute it on the host.
                $folder = "$env:LOCALAPPDATA\Packages\aimran.lab.v1.rust-build"
                $file = "$folder\AC\Temp\$RustBuild.exe"
                foreach ($item in $folder,"$folder\AC","$folder\AC\Temp",$file) {
                    if ((Get-Item -LiteralPath $item -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'Unexpected link in build output' }
                }
                $stream = [IO.File]::Open($file,'Open','Read','Read')
                try {
                    if ($stream.Length -gt 128MB -or $stream.ReadByte() -ne 77 -or $stream.ReadByte() -ne 90) { throw 'Invalid build output' }
                    $stream.Position = 0
                    $target = [IO.File]::Open("$dir\aimran-resource-engine.exe",'CreateNew','Write')
                    try { $stream.CopyTo($target) } finally { $target.Dispose() }
                } finally { $stream.Dispose() }
            } else { Copy-Item "$lab\rust\target\debug\aimran-resource-engine.exe" $dir }
        }
    }
    Grant-LabRead $dir (Get-LabSid $id)
    $entry.executable=$broker
    $entry.args=@($id,$version,'{port}')
    $entry.workingDirectory=$bin
    $entry.startupTimeoutSeconds=@{python=1260;r=660;rust=180}[$id]
}
$spec | ConvertTo-Json -Depth 8 | Set-Content "$stage\candidate.json" -Encoding utf8
Write-Output $version
