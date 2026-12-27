# Provision one independent workload. A single package receives a fresh profile
# automatically. A requirements file groups libraries that must import each other.
[CmdletBinding(DefaultParameterSetName='File')]
param(
    [ValidatePattern('\A[a-z0-9][a-z0-9-]{0,39}\z')][string]$Name,
    [Parameter(Mandatory,ParameterSetName='File')][string]$Requirements,
    [Parameter(Mandatory,ParameterSetName='Pin')]
    [ValidatePattern('\A[a-zA-Z0-9][a-zA-Z0-9_.-]*==[a-zA-Z0-9][a-zA-Z0-9_.!+-]*\z')][string]$Package,
    [ValidateSet('3.12.16','3.14.6')][string]$Python = '3.12.16'
)
$ErrorActionPreference = 'Stop'
$lab = Join-Path $env:LOCALAPPDATA 'Aimran Lab\Runtimes'
if (!$Name) {
    $prefix = if ($Package) { ($Package.Split('=')[0].ToLowerInvariant() -replace '[_.]','-') } else { 'workload' }
    $Name = $prefix.Substring(0,[Math]::Min(25,$prefix.Length)) + '-' + [guid]::NewGuid().ToString('N').Substring(0,12)
}
if ($Package) {
    $dir = Join-Path $lab 'requests'
    [IO.Directory]::CreateDirectory($dir) | Out-Null
    $Requirements = Join-Path $dir ([guid]::NewGuid().ToString('N')+'.txt')
    Set-Content -LiteralPath $Requirements -Value $Package -Encoding ascii
}
$sandbox = Join-Path (Split-Path $PSScriptRoot) 'sandbox'
& "$sandbox\Install-IsolatedProfile.ps1" -Name $Name -Requirements $Requirements -Python $Python
