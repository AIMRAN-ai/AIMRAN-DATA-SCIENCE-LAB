$ErrorActionPreference='Stop'
$lab=Join-Path $env:LOCALAPPDATA 'Aimran Lab\Runtimes'
$bin=Join-Path $lab 'tools\worker'
if(Get-Process -Name LabBroker,LabBox -ErrorAction SilentlyContinue | Where-Object { $_.Path -like "$bin\*" }){
    throw 'Stop the lab engines before updating the trusted launcher'
}
$vs=Get-ChildItem 'C:\Program Files\Microsoft Visual Studio\*\*\VC\Auxiliary\Build\vcvars64.bat' | Select-Object -First 1
if(!$vs){throw 'Install MSVC x64 build tools'}
$bin=Join-Path $lab 'tools\worker'
[IO.Directory]::CreateDirectory($bin)|Out-Null
$box=Join-Path $bin 'LabBox.exe'
$source=(Resolve-Path "$PSScriptRoot\LabBox.cpp").Path
Push-Location $bin
try{
    cmd.exe /d /c "call ""$($vs.FullName)"" >NUL && cl.exe /nologo /std:c++17 /EHsc /MT /W4 /guard:cf /O2 ""$source"" /Fe:LabBox.exe /link /DYNAMICBASE /NXCOMPAT"
    if ($LASTEXITCODE) { throw 'LabBox compilation failed' }
}finally{Pop-Location}

dotnet build "$PSScriptRoot\LabBroker.csproj" --configuration Release --output $bin --nologo
if($LASTEXITCODE){throw "Broker build failed"}

& "$PSScriptRoot\Build-PrivateTools.ps1"
