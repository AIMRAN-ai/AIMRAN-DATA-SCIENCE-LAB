. "$PSScriptRoot\Access.ps1"
Set-PythonAccess python ai '3.12.16'
$acl=Get-Acl -LiteralPath "$lab\R"
$acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new((Get-LabSid r),"ReadAndExecute","Allow"))
Set-Acl -LiteralPath "$lab\R" -AclObject $acl
Grant-LabRead "$lab\R\4.6.2" (Get-LabSid r)
Grant-LabRead "$lab\R\library" (Get-LabSid r)
"R read-only permissions granted"
Set-PythonAccess platform platform '3.14.6'
foreach($profile in Get-ChildItem "$lab\profiles" -Directory){
    $name=$profile.Name
    if($name -cnotmatch '^[a-z0-9-]{1,40}$' -or !(Test-Path "$profile\READY")){continue}
    $version=if(Select-String "$profile\pyvenv.cfg" -Pattern 'version_info = 3.14' -Quiet){'3.14.6'}else{'3.12.16'}
    Set-PythonAccess "profile-$name" "profiles\$name" $version
}
