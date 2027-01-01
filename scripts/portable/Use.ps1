# Uses the extracted app as a person does. Everything on GitHub's machine runs as an administrator and people don't,
# so this makes an ordinary user and lets them do it.
param([string] $Temp = $env:RUNNER_TEMP, [switch] $AsPerson)
$ErrorActionPreference = 'Stop'
$pictures = "$Temp\pictures"
$steps = "$pictures\steps.txt"

if ($AsPerson) {
    try {
        $me = [Security.Principal.WindowsIdentity]::GetCurrent()
        if (([Security.Principal.WindowsPrincipal] $me).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) { throw 'This is an administrator.' }
        # What came along from the administrator points to the wrong home.
        $env:USERNAME = 'person'
        $env:USERPROFILE = Get-ItemPropertyValue "HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion\ProfileList\$($me.User)" ProfileImagePath
        $env:APPDATA = "$env:USERPROFILE\AppData\Roaming"
        $env:LOCALAPPDATA = "$env:USERPROFILE\AppData\Local"
        $env:TEMP = $env:TMP = "$env:LOCALAPPDATA\Temp"
        $env:PLAYWRIGHT = "$Temp\use\node_modules\playwright-core"
        [Console]::OutputEncoding = [Text.Encoding]::UTF8
        node "$PSScriptRoot\use-app.js" "$Temp\Lab test\AIMRAN\AIMRAN.exe" $pictures 2>&1 | ForEach-Object { "$_" | Add-Content $steps }
        exit $LASTEXITCODE
    } catch {
        "$_ $($_.ScriptStackTrace)" | Add-Content $steps
        exit 1
    }
}

$password = ConvertTo-SecureString "Lab1-$(New-Guid)" -AsPlainText
$null = New-LocalUser person -Password $password
Add-LocalGroupMember Users person
$null = New-Item $pictures -ItemType Directory -Force
foreach ($right in @{ M = "$Temp\Lab test", $pictures; RX = "$Temp\use", $PSScriptRoot }.GetEnumerator()) {
    foreach ($folder in $right.Value) {
        icacls $folder /grant "person:(OI)(CI)$($right.Key)" /T /Q
        if ($LASTEXITCODE) { throw "The person can't use $folder." }
    }
}
$start = @{
    FilePath = 'pwsh'
    ArgumentList = "-NoProfile -File `"$PSCommandPath`" -Temp `"$Temp`" -AsPerson"
    Credential = [pscredential]::new('person', $password)
    LoadUserProfile = $true
    WorkingDirectory = $env:SystemRoot
    WindowStyle = 'Hidden'
    PassThru = $true
}
$run = Start-Process @start
$null = $run.Handle # Without this, the exit code is lost.
$shown = 0
$until = [DateTime]::UtcNow.AddMinutes(20)
do {
    $ended = $run.WaitForExit(2000)
    $lines = @(Get-Content $steps -ErrorAction SilentlyContinue)
    $lines | Select-Object -Skip $shown
    $shown = $lines.Count
} until ($ended -or [DateTime]::UtcNow -gt $until)
if (!$ended) {
    $run.Kill($true)
    throw 'The check did not end within 20 minutes.'
}
exit $run.ExitCode
