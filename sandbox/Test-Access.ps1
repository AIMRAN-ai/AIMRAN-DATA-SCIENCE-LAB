param([ValidatePattern('\A(python|platform|profile-[a-z0-9-]{1,40})\z')][string]$Profile="python")
$ErrorActionPreference='Stop'
$lab=Join-Path $env:LOCALAPPDATA 'Aimran Lab\Runtimes'
$bin=Join-Path $lab 'tools\worker'
$box=Join-Path $bin 'LabBox.exe'

$dir = switch($Profile){
    python {Join-Path $lab ai}
    platform {Join-Path $lab platform}
    default {Join-Path $lab "profiles\$($Profile.Substring(8))"}
}
$exe=Join-Path $dir "Scripts\python.exe"
$psi=[Diagnostics.ProcessStartInfo]::new($box)
$psi.WorkingDirectory=$dir
$psi.UseShellExecute=$false
$psi.CreateNoWindow=$true
$psi.RedirectStandardError=$true
$psi.RedirectStandardOutput=$true
$psi.RedirectStandardInput=$true
$probe=@"
import os,tempfile,sys
print(sys.version,sys.executable)
with tempfile.TemporaryFile() as f:
    f.write(b"scratch")
print("scratch OK")
for target,mode in [(os.path.join(sys.prefix,"pyvenv.cfg"),"rb+"),(sys.argv[1],"rb"),(sys.argv[2],"rb")]:
    try:
        with open(target,mode): pass
    except PermissionError:
        print("denied",mode,target)
    else:
        raise RuntimeError("unexpected access to "+target)
"@
$canary=Join-Path $bin 'host-only.txt'
if(!(Test-Path $canary)){Set-Content $canary 'boundary test'}
$other=if($Profile -eq 'platform'){"$lab\ai\pyvenv.cfg"}else{"$lab\platform\pyvenv.cfg"}
foreach($a in $Profile,$exe,'-I','-B','-c',$probe,$canary,$other){$psi.ArgumentList.Add($a)}
$p=[Diagnostics.Process]::Start($psi)
$p.StandardInput.Close()
$err=$p.StandardError.ReadToEndAsync();$out=$p.StandardOutput.ReadToEndAsync()
if(!$p.WaitForExit(300000)){$p.Kill();throw 'Sandbox check timed out'}
$err.Result;$out.Result
if($p.ExitCode -or !$out.Result.Contains('scratch OK')){throw "Sandbox probe failed $($p.ExitCode)"}
