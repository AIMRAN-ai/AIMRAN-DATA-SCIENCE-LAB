# Copy one selected data file into a fresh, read-only location for one worker.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidatePattern('\A(python|rust|r|platform|profile-[a-z0-9-]{1,40})\z')][string]$Id,
    [Parameter(Mandatory)][string]$File
)
. "$PSScriptRoot\Access.ps1"
$item=Get-Item -LiteralPath $File -Force
if ($item -isnot [IO.FileInfo] -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) -or
    $item.Extension -notin '.csv','.json','.jsonl','.parquet','.tsv','.xlsx','.arrow','.txt'){
    throw 'Select a regular data file'
}
$inbox=Join-Path $lab 'inputs'
[IO.Directory]::CreateDirectory($inbox) | Out-Null
if ((Get-Item -LiteralPath $inbox).Attributes -band [IO.FileAttributes]::ReparsePoint){throw 'Unexpected link'}
$dir=Join-Path $inbox ([guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $dir | Out-Null
$target=Join-Path $dir ('data'+$item.Extension)
[IO.File]::Copy($item.FullName,$target,$false)
$acl=Get-Acl -LiteralPath $target
$acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new((Get-LabSid $Id),'Read','Allow'))
Set-Acl -LiteralPath $target -AclObject $acl
Write-Output $target
