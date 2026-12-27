# Run the offline platform CLI without exposing the checkout, .env, or user data.
[CmdletBinding()]
param([Parameter(ValueFromRemainingArguments)][string[]]$Arguments)
. "$PSScriptRoot\Access.ps1"
$repo = Split-Path $PSScriptRoot
$folder = Join-Path $lab ('engines\versions\'+[guid]::NewGuid().ToString('N')+'\platform')
New-Item -ItemType Directory -Path $folder -Force | Out-Null
Copy-Item -LiteralPath "$repo\cli.py" -Destination $folder
foreach ($source in Get-ChildItem -LiteralPath "$repo\src" -Filter '*.py' -File -Recurse) {
    if ($source.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'Unexpected link in source tree' }
    $relative = [IO.Path]::GetRelativePath($repo,$source.FullName)
    if (!$relative.StartsWith('src\')) { throw 'Unexpected path in source tree' }
    $dest = Join-Path $folder $relative
    [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($dest)) | Out-Null
    [IO.File]::Copy($source.FullName,$dest)
}
Grant-LabRead $folder (Get-LabSid platform)
$code = 'import runpy,sys; sys.path.insert(0,sys.argv.pop(1)); runpy.run_module("cli",run_name="__main__",alter_sys=True)'
& "$bin\LabBroker.exe" platform -c $code $folder @Arguments
if ($LASTEXITCODE) { throw "Isolated CLI returned $LASTEXITCODE" }
