$ErrorActionPreference='Stop'
$lab=Join-Path $env:LOCALAPPDATA 'Aimran Lab\Runtimes'
$bin=Join-Path $lab 'tools\worker'
$box=Join-Path $bin 'LabBox.exe'
function Grant-LabRead($Path,$Identity) {
    $dir=Get-Item -LiteralPath $Path -Force
    if (!$dir.PSIsContainer -or ($dir.Attributes -band [IO.FileAttributes]::ReparsePoint)){throw "Unsafe runtime directory: $Path"}
    $acl=Get-Acl -LiteralPath $dir.FullName
    $rule=[Security.AccessControl.FileSystemAccessRule]::new($Identity,'ReadAndExecute','ContainerInherit,ObjectInherit','None','Allow')
    foreach($existing in $acl.GetAccessRules($true,$false,[Security.Principal.SecurityIdentifier])){
        if($existing.IdentityReference -eq $Identity -and $existing.AccessControlType -eq 'Allow' -and
           $existing.InheritanceFlags -eq $rule.InheritanceFlags -and $existing.PropagationFlags -eq $rule.PropagationFlags -and
           $existing.FileSystemRights -eq $rule.FileSystemRights){return}
    }
    $acl.AddAccessRule($rule)
    Set-Acl -LiteralPath $dir.FullName -AclObject $acl
}
function Get-LabSid($Name){
    $s=& $box $Name --identity
    if($LASTEXITCODE -or $s -notmatch '^S-1-15-2-[0-9-]+$'){throw "No container identity: $Name"}
    [Security.Principal.SecurityIdentifier]::new($s)
}
function Set-PythonAccess($name,$venv,$runtime) {
    $sid=Get-LabSid $name
    Grant-LabRead "$lab\$venv" $sid
    Grant-LabRead "$lab\python\cpython-$runtime-windows-x86_64-none" $sid
    "$name read-only permissions granted"
}
