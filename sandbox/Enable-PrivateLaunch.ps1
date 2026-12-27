[CmdletBinding()]
param([ValidateSet('Python','R','All')][string]$Runtime='All')
. "$PSScriptRoot\Access.ps1"
. "$PSScriptRoot\PrivateEntries.ps1"
if (!(Test-Path "$lab\engines\.isolated")) { throw 'Enable the tested broker deployment first.' }
if ($Runtime -in 'Python','All') {
    # Each base has its own identity. Direct use of the base interpreter never
    # acquires the permissions of a profile which happens to share that base.
    foreach ($version in '3.12.16','3.14.6') {
        $base = Join-Path $lab "python\cpython-$version-windows-x86_64-none"
        $id = 'base-' + $version.Replace('.','-')
        Grant-LabRead $base (Get-LabSid $id)
        Set-PythonEntries $base $id $version
        & "$base\python.exe" -I -S -c 'import sys; assert sys.flags.isolated; print(sys.version)'
        if ($LASTEXITCODE) { throw "Base interpreter failed: $version" }
    }
    Set-PythonEntries "$lab\platform\Scripts" platform '3.14.6'
    Set-PythonEntries "$lab\ai\Scripts" python '3.12.16'
    foreach ($dir in Get-ChildItem -LiteralPath "$lab\profiles" -Directory) {
        if (!(Test-Path -LiteralPath "$dir\Scripts\python.exe")) { continue }
        if ($dir.Name -cnotmatch '\A[a-z0-9][a-z0-9-]{0,39}\z' -or ($dir.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
            throw "Unexpected profile $dir"
        }
        $version = if (Select-String -LiteralPath "$dir\pyvenv.cfg" -Pattern 'version_info = 3.14' -Quiet) {'3.14.6'} else {'3.12.16'}
        # Failed profiles stay inactive. They never receive read/execute grants.
        Set-PythonEntries "$dir\Scripts" "profile-$($dir.Name)" $version
        "$($dir.Name) guarded"
    }
}
if ($Runtime -in 'R','All') {
    $dir = Join-Path $lab 'R\4.6.2\bin'
    foreach ($exe in 'x64\Rscript.exe','x64\Rterm.exe','x64\R.exe','Rscript.exe','R.exe') {
        Set-PrivateEntry "$dir\$exe" r "$lab\R"
    }
    & "$dir\Rscript.exe" -e 'stopifnot(2 + 3 == 5); print(R.version.string)'
    if ($LASTEXITCODE) { throw 'Rscript check failed' }
}
