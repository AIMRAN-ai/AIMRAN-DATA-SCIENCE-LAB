# Run the real executable paths as an ordinary caller would, without LabBroker.
$ErrorActionPreference='Stop'
$lab = Join-Path $env:LOCALAPPDATA 'Aimran Lab\Runtimes'
$dirs = @("$lab\ai\Scripts", "$lab\platform\Scripts",
    "$lab\python\cpython-3.12.16-windows-x86_64-none", "$lab\python\cpython-3.14.6-windows-x86_64-none")
foreach ($profile in Get-ChildItem "$lab\profiles" -Directory) {
    if (Test-Path -LiteralPath "$profile\READY") { $dirs += "$profile\Scripts" }
}
$probe = @"
import ctypes, os, sys, tempfile
from ctypes import wintypes
k = ctypes.WinDLL('kernel32')
a = ctypes.WinDLL('advapi32')
token = wintypes.HANDLE()
flag = wintypes.DWORD()
length = wintypes.DWORD()
assert a.OpenProcessToken(wintypes.HANDLE(-1), 8, ctypes.byref(token))
assert a.GetTokenInformation(token, 29, ctypes.byref(flag), 4, ctypes.byref(length)) and flag.value
assert k.IsProcessInJob(wintypes.HANDLE(-1), None, ctypes.byref(flag)) and flag.value
assert sys.flags.isolated
assert 'AIMRAN_HOST_SENTINEL' not in os.environ
for path,mode in ((sys.argv[1],'rb'), (sys.executable,'rb+')):
    try:
        with open(path,mode): pass
    except PermissionError:
        pass
    else:
        raise AssertionError('Unexpected access: '+path)
with tempfile.TemporaryFile() as tmp:
    tmp.write(b'ok')
print('BOUNDARY_OK')
"@
$hostOnly = "$lab\engines\engines.json"
if (!(Test-Path -LiteralPath $hostOnly)) {throw 'Missing managed manifest'}
foreach ($dir in $dirs) {
    foreach ($file in 'python.exe','pythonw.exe') {
        $path = Join-Path $dir $file
        if (!(Test-Path -LiteralPath "$path.lab")) {throw "Missing guard configuration: $path"}
        $start = [Diagnostics.ProcessStartInfo]::new($path)
        $start.UseShellExecute = $false
        $start.CreateNoWindow = $true
        $start.RedirectStandardInput = $true
        $start.RedirectStandardOutput = $true
        $start.RedirectStandardError = $true
        $start.Environment['AIMRAN_HOST_SENTINEL'] = 'test'
        foreach ($arg in '-c',$probe,$hostOnly) { $start.ArgumentList.Add($arg) }
        $p = [Diagnostics.Process]::Start($start)
        try {
            $p.StandardInput.Close()
            $stdout = $p.StandardOutput.ReadToEndAsync()
            $stderr = $p.StandardError.ReadToEndAsync()
            if (!$p.WaitForExit(180000)) { $p.Kill($true); throw "$path timed out" }
            if ($p.ExitCode -or !$stdout.Result.Contains('BOUNDARY_OK')) {
                throw "$path exit $($p.ExitCode) $($stderr.Result.Substring(0,[Math]::Min(1200,$stderr.Result.Length)))"
            }
        } finally { $p.Dispose() }
    }
    "$dir passed both launch checks"
}
foreach ($entry in 'bin\Rscript.exe','bin\x64\Rscript.exe') {
    & "$lab\R\4.6.2\$entry" -e 'stopifnot(!file.exists(commandArgs(TRUE)[1]), grepl("aimran.lab.v1.r", tempdir(),fixed=TRUE))' $hostOnly
    if ($LASTEXITCODE) {throw "Direct R check failed: $entry"}
}
'Rscript checks passed'
