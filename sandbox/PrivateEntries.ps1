# Deployment uses same-directory atomic replacements. The original Python
# launchers are retained in compressed backups outside every workload ACL.
function Set-PrivateEntry([string]$Path,[string]$Identity,[string]$Library) {
    $windowless = (Split-Path $Path -Leaf) -in 'pythonw.exe','Rgui.exe'
    $launcher = if ($windowless) { "$lab\tools\direct\LabDirectW.exe" } else { "$lab\tools\direct\LabDirect.exe" }
    $config = $Identity + [char]10 + $Library
    $hash = (Get-FileHash -LiteralPath $launcher).Hash
    $parent = (Get-Item -LiteralPath (Split-Path $Path)).FullName
    if (!$parent.StartsWith("$lab\",[StringComparison]::OrdinalIgnoreCase) -or
        ((Get-Item -LiteralPath $parent).Attributes -band [IO.FileAttributes]::ReparsePoint)) { throw 'Unexpected entry location' }
    if (Test-Path -LiteralPath "$Path.lab") {
        if ([IO.File]::ReadAllText("$Path.lab") -cne $config) { throw "Conflicting launcher settings for $Path" }
        if ((Test-Path -LiteralPath $Path) -and (Get-FileHash -LiteralPath $Path).Hash -eq $hash) {return}
    }
    if (Test-Path -LiteralPath $Path) {
        if ((Get-Item -LiteralPath $Path).Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'Unexpected executable link' }
        $original = (Get-FileHash -LiteralPath $Path).Hash
        if ($Identity -in 'r','r-gui','r-tools' -or $Library -eq "$Path.lab-original") {
            # R front ends need their original native binary in the same directory.
            $backup = "$Path.lab-original"
            if (!(Test-Path -LiteralPath $backup)) { [IO.File]::Copy($Path,$backup) }
            if ((Get-FileHash -LiteralPath $backup).Hash -ne $original -and !(Test-Path "$Path.lab")) { throw 'R backup mismatch' }
        } else {
            $relative = [IO.Path]::GetRelativePath($lab,$Path)
            $backup = Join-Path $lab "tools\originals\$relative.$original.gz"
            [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($backup)) | Out-Null
            if (!(Test-Path -LiteralPath $backup)) {
                $src = [IO.File]::OpenRead($Path)
                try {
                    $zip = [IO.Compression.GZipStream]::new([IO.File]::Open($backup,'CreateNew','Write'),[IO.Compression.CompressionMode]::Compress)
                    try { $src.CopyTo($zip) } finally { $zip.Dispose() }
                } finally { $src.Dispose() }
            }
            $zip = [IO.Compression.GZipStream]::new([IO.File]::OpenRead($backup),[IO.Compression.CompressionMode]::Decompress)
            try { if ([Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($zip)) -ne $original) {throw 'Backup mismatch'} }
            finally { $zip.Dispose() }
        }
    }
    if (!(Test-Path -LiteralPath "$Path.lab")) { [IO.File]::WriteAllText("$Path.lab",$config) }
    $temp = Join-Path $parent ([guid]::NewGuid().ToString('N')+'.tmp')
    [IO.File]::Copy($launcher,$temp)
    if (Test-Path -LiteralPath $Path) { [IO.File]::Move($temp,$Path,$true) }
    else { [IO.File]::Move($temp,$Path) }
}

function Set-PythonEntries([string]$Directory,[string]$Identity,[string]$Version) {
    $digits = switch ($Version) { '3.12.16' {'312'} '3.14.6' {'314'} default {throw 'Unknown Python runtime'} }
    $dll = Join-Path $lab "python\cpython-$Version-windows-x86_64-none\python$digits.dll"
    if (!(Test-Path -LiteralPath $dll)) { throw "Missing CPython library $dll" }
    foreach ($exe in 'python.exe','pythonw.exe') { Set-PrivateEntry "$Directory\$exe" $Identity $dll }
}
