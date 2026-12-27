[CmdletBinding()]
param([Parameter(Mandatory)][ValidatePattern('\A[0-9a-f]{32}\z')][string]$Version)
$ErrorActionPreference='Stop'
$lab=Join-Path $env:LOCALAPPDATA 'Aimran Lab\Runtimes'
$bin=Join-Path $lab 'tools\worker'
$engines=Join-Path $lab 'engines'
$stage=Join-Path $engines "versions\$Version"
$active=Join-Path $engines 'engines.json'
if(!(Test-Path "$engines\.managed") -or !(Test-Path $active)){throw 'Expected the managed lab installation'}
if(Test-Path "$env:APPDATA\AIMRAN Lab\Engines\engines.json"){throw 'An operator manifest exists. Resolve it before enabling isolation.'}
foreach($path in $lab,$bin,$engines,$stage,$active,"$bin\LabBox.exe","$bin\LabBroker.exe","$stage\candidate.json","$stage\passed"){
    if((Get-Item -LiteralPath $path -Force).Attributes -band [IO.FileAttributes]::ReparsePoint){throw "Unexpected link at $path"}
}
$bytes=[IO.File]::ReadAllBytes("$stage\candidate.json")
$hash=[Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($bytes))
if($hash -cne (Get-Content "$stage\passed" -Raw).Trim()){throw 'Untested manifest'}
$spec=[Text.Encoding]::UTF8.GetString($bytes) | ConvertFrom-Json
if(($spec.engines.id -join ',') -cne 'python,rust,r'){throw 'Unexpected engine list'}
foreach($entry in $spec.engines){
    $id=$entry.id
    if($entry.defaultPort -ne @{python=8100;rust=8200;r=8300}[$id] -or $entry.executable -ne "$bin\LabBroker.exe" -or $entry.workingDirectory -ne $bin -or
       $entry.args.Count -ne 3 -or $entry.args[0] -cne $id -or $entry.args[1] -cne $Version -or
       $entry.args[2] -cne '{port}'){throw "Unexpected launch command for $id"}
}
$backup="$stage\previous.json"
if(Test-Path $backup){throw 'This snapshot has already been activated'}
$temp=Join-Path $engines ([guid]::NewGuid().ToString('N')+'.tmp')
[IO.File]::WriteAllBytes($temp,$bytes)
if(!(Test-Path "$engines\.isolated")){New-Item -ItemType File "$engines\.isolated" | Out-Null}
[IO.File]::Replace($temp,$active,$backup)
"Enabled isolated lab snapshot $Version. Restart both hosts."
