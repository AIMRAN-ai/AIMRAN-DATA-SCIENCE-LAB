[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [ValidatePattern('\A(python|platform|profile-[a-z0-9-]{1,40})\z')]
    [string]$Id
)
. "$PSScriptRoot\Access.ps1"
$dir = switch($Id){
    python {Join-Path $lab 'ai'}
    platform {Join-Path $lab 'platform'}
    default {Join-Path $lab "profiles\$($Id.Substring(8))"}
}
# Run all imports and metadata inspection under the same OS identity as the workload.
$code = Get-Content -Raw -LiteralPath "$PSScriptRoot\check_packages.py"
$psi = [Diagnostics.ProcessStartInfo]::new($box)
$psi.WorkingDirectory = $dir
$psi.UseShellExecute = $false
$psi.CreateNoWindow = $true
$psi.RedirectStandardError = $true
$psi.RedirectStandardOutput = $true
$psi.RedirectStandardInput = $true
foreach($item in $Id,"$dir\Scripts\python.exe",'-I','-B','-c',$code){
    $psi.ArgumentList.Add($item)
}
$p = [Diagnostics.Process]::Start($psi)
try {
    $p.StandardInput.Close()
    $buffer = [char[]]::new(8192)
    $err = $p.StandardError.ReadBlockAsync($buffer,0,$buffer.Length)
    $p.StandardOutput.Close()
    if(!$p.WaitForExit(1200000)){$p.Kill();throw "Package check timed out for $Id"}
    $message = [string]::new($buffer,0,$err.Result) -replace '[\x00-\x1f\x7f-\x9f]',' '
    if($p.ExitCode -or !$message.Trim().EndsWith('LAB_PACKAGES_OK')){throw "Package check failed for $Id $message"}
    "$Id package check passed"
} finally { $p.Dispose() }
