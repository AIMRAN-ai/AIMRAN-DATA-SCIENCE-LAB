# Assemble the approved Rust engine from a locked, reviewed dependency cache.
# Only the source snapshot and cached libraries are readable to the build worker.
[CmdletBinding()]
param()
. "$PSScriptRoot\Access.ps1"
$source = Join-Path (Split-Path $PSScriptRoot) 'AIMRAN Data Science Lab\rust-engine'
$rust = "$lab\rust"
$tc = "$rust\rustup\toolchains\1.95.0-x86_64-pc-windows-msvc"
$deps = "$rust\target\debug\deps"
$id = 'rust-build'
$sid = Get-LabSid $id
$job = [guid]::NewGuid().ToString('N')
$stage = "$lab\builds\$job"
New-Item -ItemType Directory -Path "$stage\src" -Force | Out-Null
Copy-Item -LiteralPath "$source\Cargo.toml","$source\Cargo.lock" -Destination $stage
Copy-Item "$source\src\*.rs" -Destination "$stage\src"
$lock = "$lab\tools\rust-inputs.json"
if (!(Test-Path $lock)) {throw 'Register the reviewed dependency cache first.'}
$expected = Get-Content -LiteralPath $lock -Raw | ConvertFrom-Json -AsHashtable
foreach ($file in 'Cargo.toml','Cargo.lock') {
    if ($expected[$file] -ne (Get-FileHash "$stage\$file").Hash) {throw "Dependency inputs changed: $file"}
}
$compiler = "$tc\bin\rustc.exe"
$link = (Get-Item 'C:\Program Files\Microsoft Visual Studio\*\*\VC\Tools\MSVC\*\bin\Hostx64\x64\link.exe' | Select-Object -First 1).FullName
if (!$link) {throw 'MSVC x64 linker required'}
$vc = ([IO.FileInfo]$link).Directory.Parent.Parent.Parent.FullName
$kit = 'C:\Program Files (x86)\Windows Kits\10\Lib\10.0.26100.0'
$dest = "$env:LOCALAPPDATA\Packages\aimran.lab.v1.$id\AC\Temp\$job.exe"
$flags = @('--edition=2024','--crate-name','aimran_resource_engine','--crate-type','bin',
    '-C',"linker=$link",'-C','debuginfo=0','-C','codegen-units=4','-L',"dependency=$deps")
foreach ($dir in "$vc\lib\x64","$kit\um\x64","$kit\ucrt\x64") {
    if (!(Test-Path $dir)) {throw "Missing SDK path: $dir"}
    $flags += @('-L',"native=$dir")
}
$inputs = Get-ChildItem $deps -File | Where-Object Extension -in '.rlib','.dll','.lib','.rmeta'
if ($inputs.Count -ne $expected.libraries.Count) { throw 'Dependency cache has changed' }
foreach ($file in $inputs) {
    if (($file.Attributes -band [IO.FileAttributes]::ReparsePoint) -or
        (Get-FileHash -LiteralPath $file.FullName).Hash -ne $expected.libraries[$file.Name]) { throw "Unexpected artifact $file" }
}
foreach ($name in $expected.direct) {
    $lib = @(Get-ChildItem "$deps\lib$name-*.rlib")
    if ($lib.Count -ne 1) {throw "Expected one pinned copy of $name"}
    $flags += @('--extern',"$name=$($lib[0].FullName)")
}
$flags += @('src\main.rs','-o',$dest)
Grant-LabRead $tc $sid
Grant-LabRead $deps $sid
Grant-LabRead $stage $sid
$psi = [Diagnostics.ProcessStartInfo]::new($box)
$psi.WorkingDirectory = $stage
$psi.UseShellExecute = $false
$psi.CreateNoWindow = $true
$psi.RedirectStandardInput = $true
$psi.RedirectStandardOutput = $true
$psi.RedirectStandardError = $true
foreach ($arg in @($id,$compiler)+$flags) { $psi.ArgumentList.Add($arg) }
$p = [Diagnostics.Process]::Start($psi)
try {
    $p.StandardInput.Close()
    $drain = $p.StandardOutput.BaseStream.CopyToAsync([IO.Stream]::Null)
    $buffer = [char[]]::new(16384)
    $errorText = $p.StandardError.ReadBlockAsync($buffer,0,$buffer.Length)
    if (!$p.WaitForExit(1800000)) { $p.Kill($true); throw 'Build timeout' }
    $message = [string]::new($buffer,0,$errorText.Result) -replace '[\x00-\x09\x0b-\x1f\x7f-\x9f]',' '

    if ($p.ExitCode -and $message -match 'could not exec the linker' -and $message -match 'os error 5') {
        # On Windows a nested spawn with NUL stdin is denied to AppContainer.
        # rustc has already generated the allocator shim and all codegen units.
        # Link only this invocation's objects, using a new job with the same SID.
        $scratch = Split-Path $dest
        $objs = @(Get-ChildItem -LiteralPath $scratch -Filter "$job.*.rcgu.o" -File)
        if ($objs.Count -ne 5 -or ($objs | Where-Object { $_.Attributes -band [IO.FileAttributes]::ReparsePoint })) {
            throw 'Expected four Rust codegen units and one allocator object'
        }
        $core = "$tc\lib\rustlib\x86_64-pc-windows-msvc\lib"
        $options = @('/NOLOGO','/SUBSYSTEM:CONSOLE','/MACHINE:X64','/OPT:REF','/OPT:ICF','/DYNAMICBASE','/NXCOMPAT','/INCREMENTAL:NO',"/OUT:$dest")
        foreach ($dir in "$vc\lib\x64","$kit\um\x64","$kit\ucrt\x64",$core) { $options += "/LIBPATH:$dir" }
        $options += $objs.FullName
        $options += @($inputs | Where-Object Extension -eq '.rlib' | ForEach-Object Name)
        $options += @(Get-ChildItem "$core\*.rlib" | Where-Object Name -NotMatch 'libtest-|libpanic_abort-' | ForEach-Object Name)
        $options += 'advapi32.lib bcrypt.lib crypt32.lib dbghelp.lib iphlpapi.lib kernel32.lib ntdll.lib ole32.lib oleaut32.lib pdh.lib powrprof.lib psapi.lib secur32.lib shell32.lib user32.lib userenv.lib version.lib ws2_32.lib synchronization.lib msvcrt.lib winhttp.lib wtsapi32.lib setupapi.lib cfgmgr32.lib' -split ' '
        $psi.WorkingDirectory = $deps
        $psi.ArgumentList.Clear()
        foreach ($arg in @($id,$link)+$options) {$psi.ArgumentList.Add($arg)}
        $ld = [Diagnostics.Process]::Start($psi)
        try {
            $ld.StandardInput.Close()
            $out = $ld.StandardOutput.ReadToEndAsync()
            $err = $ld.StandardError.ReadToEndAsync()
            if (!$ld.WaitForExit(300000)) { $ld.Kill($true); throw 'Link timeout' }
            if ($ld.ExitCode -or !(Test-Path -LiteralPath $dest -PathType Leaf)) {
                $text = $err.Result+$out.Result
                throw "Link failed: $($text.Substring(0,[Math]::Min(1200,$text.Length)))"
            }
            $message = $err.Result
        } finally { $ld.Dispose() }
    } elseif ($p.ExitCode -or !(Test-Path -LiteralPath $dest -PathType Leaf)) {
        throw "Rust build failed $($message.Substring(0,[Math]::Min(1100,$message.Length)))"
    }
    Write-Verbose $message
    Write-Output $job
} finally { $p.Dispose() }
