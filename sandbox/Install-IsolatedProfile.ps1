# No interpreter from the destination is started outside its own AppContainer.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Name,
    [Parameter(Mandatory)][string]$Requirements,
    [ValidateSet('3.12.16','3.14.6')][string]$Python = '3.12.16'
)
. "$PSScriptRoot\Access.ps1"
. "$PSScriptRoot\PrivateEntries.ps1"
if ($Name -cnotmatch '\A[a-z0-9][a-z0-9-]{0,39}\z' -or $Name -match '^(con|nul|aux|prn|com\d|lpt\d)$') {
    throw 'Use a non-reserved profile name with 1-40 lowercase letters, digits or hyphens.'
}
$pins = @(Get-Content -LiteralPath $Requirements | ForEach-Object { ($_ -split '#',2)[0].Trim() } | Where-Object { $_ })
if (!$pins.Count -or ($pins | Where-Object { $_ -notmatch '\A[a-zA-Z0-9][a-zA-Z0-9_.-]*==[a-zA-Z0-9][a-zA-Z0-9_.!+-]*\z' })) {
    throw 'Use one package==version per line. URLs, options and nested files are disabled.'
}
if (!($pins -match '^packaging==')) { $pins += 'packaging==25.0' }
$relay = Join-Path $lab 'tools\installer\PackageRelay.exe'
$base = Join-Path $lab "python\cpython-$Python-windows-x86_64-none"
$target = Join-Path $lab "profiles\$Name"
$id = 'install-' + [guid]::NewGuid().ToString('N')
$inputDir = Join-Path $lab "install\$id"
foreach ($item in $box,$relay,"$base\python.exe") {
    if (!(Test-Path -LiteralPath $item -PathType Leaf)) { throw "Missing trusted tool $item" }
}
foreach ($parent in $lab,"$lab\profiles","$lab\install",$base) {
    [IO.Directory]::CreateDirectory($parent) | Out-Null
    if ((Get-Item -LiteralPath $parent).Attributes -band [IO.FileAttributes]::ReparsePoint) { throw "Unexpected link at $parent" }
}
if (Test-Path -LiteralPath $target) { throw 'Profile exists. Choose a new name.' }
New-Item -ItemType Directory -Path $target | Out-Null
New-Item -ItemType Directory -Path $inputDir | Out-Null
$pins | Set-Content -LiteralPath "$inputDir\requirements.in" -Encoding ascii
Copy-Item -LiteralPath "$PSScriptRoot\installer\install.py" -Destination $inputDir
Copy-Item -LiteralPath "$inputDir\requirements.in" -Destination $target
# The reviewed local wheel is required by the profiling stack.
$localWheel = "$lab\wheels\htmlmin-0.1.12-py3-none-any.whl"
if (($pins -match '^ydata-profiling==') -and (Test-Path $localWheel)) {
    Copy-Item -LiteralPath $localWheel -Destination $inputDir
}
$sid = Get-LabSid $id
Grant-LabRead $inputDir $sid
Grant-LabRead $base $sid
& $relay $id $Name $Python
if ($LASTEXITCODE) { throw "Installation failed. $Name is inactive." }
$scripts = New-Item -ItemType Directory -Path "$target\Scripts"
@("home = $base","version_info = $Python",'include-system-site-packages = false') |
    Set-Content -LiteralPath "$target\pyvenv.cfg" -Encoding utf8
Set-PythonEntries $scripts.FullName "profile-$Name" $Python
Set-PythonAccess "profile-$Name" "profiles\$Name" $Python | Out-Null
& "$PSScriptRoot\Test-LabPackages.ps1" -Id "profile-$Name"
Set-Content -LiteralPath "$target\READY" -Value (Get-FileHash "$target\requirements.lock").Hash
"Use sandbox\Invoke-LabProfile.ps1 -Name $Name -Code <python>"
