$ErrorActionPreference='Stop'
$lab=Join-Path $env:LOCALAPPDATA 'Aimran Lab\Runtimes'
$tools=Join-Path $lab 'tools\direct'
[IO.Directory]::CreateDirectory($tools) | Out-Null
$vs=Get-ChildItem 'C:\Program Files\Microsoft Visual Studio\*\*\VC\Auxiliary\Build\vcvars64.bat' | Select-Object -First 1
if(!$vs){throw 'Install MSVC x64 build tools'}
Push-Location $tools
try{
    $files="""$PSScriptRoot\LabBox.cpp"" ""$PSScriptRoot\LabDirect.cpp"""
    foreach ($name in 'LabDirect','LabDirectW') {
        $mode=if ($name -eq 'LabDirectW') { '/DLAB_WINDOWLESS' } else { '' }
        cmd.exe /d /c "call ""$($vs.FullName)"" >NUL && cl.exe /nologo /std:c++17 /EHsc /MT /W3 /guard:cf /O2 /DLAB_DIRECT $mode $files /Fe:$name.exe /link /DYNAMICBASE /NXCOMPAT"
        if ($LASTEXITCODE) { throw "Compilation failed: $name" }
    }
} finally { Pop-Location }
dotnet build "$PSScriptRoot\installer\PackageRelay.csproj" -c Release --nologo -o "$lab\tools\installer"
if($LASTEXITCODE){throw 'Installer build failed'}
