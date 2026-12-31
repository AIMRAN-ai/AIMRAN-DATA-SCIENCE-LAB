# Run on a clean x64 Windows build agent after publishing the desktop and Rust engine.
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
Set-Location "$PSScriptRoot/../.."
$src = 'AIMRAN Data Science Lab'
$root = "$pwd/publish/AIMRAN"
$eng = "$root/engines"
$py = "$eng/python"
$r = "$eng/r"
if (Test-Path $root) { throw "Use a clean staging directory: $root" }
New-Item -ItemType Directory -Path $py,"$py/routers",$r,"$eng/rust","$root/Data","$root/Versions" | Out-Null
Copy-Item "publish/client/$src.exe" "$root/AIMRAN.exe"
Copy-Item LICENSE,"$PSScriptRoot/START-HERE.txt" $root
Copy-Item "$src/rust-engine/target/release/aimran-resource-engine.exe" "$eng/rust/"
Copy-Item "$src/rust-engine/Cargo.lock" "$root/Versions/"
Copy-Item "$src/ai-engine/*.py" $py
Copy-Item "$src/ai-engine/routers/*.py" "$py/routers/"
Copy-Item "$src/r-engine/entrypoint.R","$src/r-engine/plumber_api.R" $r
Copy-Item "$src/r-engine/R" $r -Recurse

# Copy only the interpreter distribution. Never copy a checkout's env, pip cache or user site.
$base = python -I -c "import sys; assert sys.version_info[:2]==(3,12); print(sys.base_prefix)"
Copy-Item "$base/python.exe","$base/*.dll","$base/LICENSE.txt" $py
Copy-Item "$base/DLLs" "$py/DLLs" -Recurse
# Preserve the directory names of stdlib packages (especially Lib/encodings).
python -I -c "import shutil,sys; shutil.copytree(sys.argv[1],sys.argv[2],ignore=shutil.ignore_patterns('site-packages','__pycache__','*.pyc','ensurepip','idlelib','turtledemo','test','tkinter'))" "$base/Lib" "$py/Lib"
& "$py/python.exe" -I -B -c "import encodings, ssl, json, sqlite3; print(ssl.OPENSSL_VERSION)"
$site = "$py/Lib/site-packages"
python -I -m pip install --disable-pip-version-check --only-binary=:all: --no-compile --target "$site" -r "$src/ai-engine/requirements-models.txt" pip==26.3.1
python -I -m pip freeze --path "$site" | Set-Content "$root/Versions/python.txt"
# pip is for packages that a person adds. They go into that person's own folder, never in here.
# Console entry points reference the build machine. The engine uses the interpreter directly.
if (Test-Path "$site/bin") { Remove-Item -LiteralPath "$site/bin" -Recurse -Force }
if (Test-Path "$site/Scripts") { Remove-Item -LiteralPath "$site/Scripts" -Recurse -Force }
$rhome = Rscript --vanilla -e "cat(normalizePath(R.home(), winslash='/'))"
Remove-Item Env:R_HOME -ErrorAction SilentlyContinue
Copy-Item $rhome "$root/R" -Recurse
$env:R_LIBS_USER = "$root/R/library"
& "$root/R/bin/Rscript.exe" --vanilla "$PSScriptRoot/Dependencies.R" "$root/Versions/R.csv"
$manifest = Get-Content "$src/AimranDataScienceLab.Shared/engines.json" -Raw | ConvertFrom-Json
foreach ($entry in $manifest.engines) {
    $entry.startupTimeoutSeconds = 180
    if ($entry.id -eq 'r') {
        $entry.executable = '../R/bin/x64/Rterm.exe'
        $entry.args = @('--vanilla','--slave','-f','entrypoint.R','--args','--port','{port}')
    }
}
$manifest | ConvertTo-Json -Depth 10 | Set-Content "$eng/engines.json" -Encoding utf8NoBOM
New-Item -ItemType File -Path "$eng/.managed","$eng/.portable" | Out-Null
"day,orders","1,184","2,210","3,198","4,243","5,232","6,260","7,295","8,267","9,291","10,316" | Set-Content "$root/Data/orders.csv"
$bad = Get-ChildItem $root -Force -Recurse -File | Where-Object {
    # R ships these two public indexes. No account or workspace databases belong here.
    [IO.Path]::GetRelativePath($root, $_.FullName).Replace('\','/') -notin @('R/doc/KEYWORDS.db','R/share/licenses/license.db') -and
    $_.Name -match '^\.env($|\.)|^\.Renviron$|^users\.json$|\.(pfx|key|db|sqlite|sqlite3|log|user)$'
}
if ($bad) { $bad.FullName; throw 'Unexpected private files in package' }
$dest = New-Item -ItemType Directory -Force publish/downloads
$name = 'AIMRAN-2.0.1-Windows-x64-Offline.zip'
Push-Location publish
try { 7z a -tzip -mx=5 "$dest/$name" AIMRAN | Select-Object -Last 6 } finally { Pop-Location }
"$((Get-FileHash "$dest/$name").Hash.ToLower())  $name" | Set-Content "$dest/SHA256SUMS.txt" -Encoding ascii
Get-Content "$dest/SHA256SUMS.txt"
