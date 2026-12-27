[CmdletBinding()]
param([switch]$Activate)
. "$PSScriptRoot\Access.ps1"
. "$PSScriptRoot\PrivateEntries.ps1"
if (!(Test-Path "$lab\engines\.isolated")) {throw 'Activate Lab isolation first'}
$commands = "$lab\tools\commands"
[IO.Directory]::CreateDirectory($commands) | Out-Null
$rustBin = "$lab\rust\rustup\toolchains\1.95.0-x86_64-pc-windows-msvc\bin"
$rBin = "$lab\R\4.6.2\bin\x64"
$environment = "$lab\python\cpython-3.12.16-windows-x86_64-none"
$proxy = "$lab\rust\cargo\bin"
function Grant-LabToolFile($path,$id) {
    $sid = Get-LabSid $id
    $item = Get-Item -LiteralPath $path
    if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) {throw "Unexpected link at $path"}
    $acl = Get-Acl -LiteralPath $item.FullName
    $acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new($sid,'ReadAndExecute','Allow'))
    Set-Acl -LiteralPath $item.FullName -AclObject $acl
}
function Add-LabCommand($name,$id,$target) {
    if (!(Test-Path -LiteralPath $target -PathType Leaf)) { throw "Missing tool: $target" }
    $file = "$commands\$name.exe"
    Set-PrivateEntry $file $id $target
}
# These front ends call installed binaries directly under a restricted token.
# No changes to machine PATH, registry, SDK installs or global package caches.
$node = "$lab\tools\node"
if (!(Test-Path $node)) {
    New-Item -ItemType Directory -Path "$node\node_modules" -Force | Out-Null
    Copy-Item -LiteralPath "$env:ProgramFiles\nodejs\node.exe" -Destination $node
    Copy-Item -LiteralPath "$env:ProgramFiles\nodejs\node_modules\npm" -Destination "$node\node_modules" -Recurse
}
foreach ($name in 'npm','npx') {
    Grant-LabRead $node (Get-LabSid "tool-$name")
    Add-LabCommand $name "tool-$name" "$node\node.exe"
}
Add-LabCommand dotnet tool-dotnet "$env:ProgramFiles\dotnet\dotnet.exe"
Grant-LabRead $environment (Get-LabSid tool-pip)
Add-LabCommand pip tool-pip "$environment\python.exe"
Grant-LabRead (Split-Path $rustBin) (Get-LabSid rust-build)
foreach ($name in 'cargo','rustc','rustdoc') {
    Add-LabCommand $name rust-build "$rustBin\$name.exe"
}
Grant-LabToolFile "$lab\tools\uv.exe" tool-uv
Add-LabCommand uv tool-uv "$lab\tools\uv.exe"
foreach ($name in 'r-gui','r-tools') {
    $sid = Get-LabSid $name
    $acl = Get-Acl "$lab\R"
    if (!($acl.GetAccessRules($true,$false,[Security.Principal.SecurityIdentifier]) | Where-Object IdentityReference -eq $sid)) {
        $acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new($sid,'ReadAndExecute','Allow'))
        Set-Acl "$lab\R" -AclObject $acl
    }
    Grant-LabRead "$lab\R\4.6.2" $sid
    Grant-LabRead "$lab\R\library" $sid
}
if (!$Activate) {return}
# Resolve each pinned Rust tool directly. Preserve rustup's symlinks.
foreach ($name in 'cargo','rustc','rustdoc') {
    $path = "$rustBin\$name.exe"
    Set-PrivateEntry $path rust-build "$path.lab-original"
    $aliasPath = "$proxy\$name.exe"
    if ((Get-Item -LiteralPath $aliasPath).Target -ne 'rustup.exe') { throw "Unexpected proxy: $aliasPath" }
    $config = "rust-build"+[char]10+"$path.lab-original"
    if ((Test-Path "$aliasPath.lab") -and [IO.File]::ReadAllText("$aliasPath.lab") -cne $config) {throw 'Conflicting proxy'}
    [IO.File]::WriteAllText("$aliasPath.lab",$config)
}
# Keep the original rustup filename for rustup's own argv handling.
$nativeDir = "$lab\tools\rustup-original"
[IO.Directory]::CreateDirectory($nativeDir) | Out-Null
if (!(Test-Path "$nativeDir\rustup.exe")) { [IO.File]::Copy("$proxy\rustup.exe","$nativeDir\rustup.exe") }
Grant-LabRead $nativeDir (Get-LabSid tool-rustup)
Set-PrivateEntry "$proxy\rustup.exe" tool-rustup "$nativeDir\rustup.exe"
Add-LabCommand rustup tool-rustup "$nativeDir\rustup.exe"
Set-PrivateEntry "$lab\tools\uv.exe" tool-uv "$lab\tools\uv.exe.lab-original"
Grant-LabToolFile "$lab\tools\uv.exe.lab-original" tool-uv
Grant-LabToolFile "$lab\tools\uv.exe.lab" tool-uv
Grant-LabToolFile "$lab\tools\uv.exe" tool-uv
foreach ($file in 'Rcmd.exe','Rfe.exe') {Set-PrivateEntry "$rBin\$file" r-tools "$lab\R"}
Set-PrivateEntry "$rBin\Rgui.exe" r-gui "$lab\R"
