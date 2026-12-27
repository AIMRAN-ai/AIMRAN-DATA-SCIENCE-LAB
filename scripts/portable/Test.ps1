# Exercise the exact archive, with a new extraction path and no system interpreters.
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
Set-Location "$PSScriptRoot/../.."
$extract = "$env:RUNNER_TEMP/Lab test"
7z x 'publish/downloads/AIMRAN-2.0.1-Windows-x64-Offline.zip' "-o$extract" | Select-Object -Last 5
$root = "$extract/AIMRAN"
$env:PATH = "$env:SystemRoot\System32;$env:SystemRoot"
foreach ($key in 'R_HOME','R_LIBS_USER','PYTHONPATH','PYTHONHOME','VIRTUAL_ENV') {
    [Environment]::SetEnvironmentVariable($key,$null)
}
$env:WEBVIEW2_USER_DATA_FOLDER = "$env:RUNNER_TEMP/test-webview"
$env:DOTNET_BUNDLE_EXTRACT_BASE_DIR = "$env:RUNNER_TEMP/test-client"
$env:PYTHONNOUSERSITE = '1'
$env:PYTHONUTF8 = '1'
$env:PYTHONDONTWRITEBYTECODE = '1'
Push-Location "$root/engines/python"
try {
    .\python.exe -c "import seaborn, matplotlib, pyarrow, openpyxl, skops, sklearn; print(sklearn.__version__)"
    .\python.exe iris_demo.py
} finally { Pop-Location }
$ports = 8100,8200,8300
if (Get-NetTCPConnection -State Listen | Where-Object LocalPort -in $ports) { throw 'Test ports occupied' }
$p = Start-Process "$root/AIMRAN.exe" -WorkingDirectory $root -PassThru
try {
    foreach ($port in $ports) {
        $deadline = [DateTime]::UtcNow.AddSeconds(210)
        while ($true) {
            $p.Refresh()
            if ($p.HasExited) { throw "Desktop exited $($p.ExitCode)" }
            try {
                $status = Invoke-RestMethod "http://127.0.0.1:$port/health" -TimeoutSec 4
                if (@($status.status)[0] -eq 'healthy') { break }
            } catch { }
            if ([DateTime]::UtcNow -gt $deadline) {
                Get-Process python,Rscript,Rterm,aimran-resource-engine -ErrorAction SilentlyContinue | Format-Table Name,Path
                Get-Content "$root/work/r/startup.log" -Tail 12 -ErrorAction SilentlyContinue
                # Reproduce startup in the foreground to show import or DLL errors.
                $entry = (Get-Content "$root/engines/engines.json" -Raw | ConvertFrom-Json).engines | Where-Object defaultPort -eq $port
                $env:AIMRAN_MANAGED = '1'
                $env:AIMRAN_PORTABLE = '1'
                $env:R_LIBS_USER = "$root/R/library"
                Push-Location "$root/engines/$($entry.workingDirectory)"
                try {
                    $arguments = $entry.args -replace '\{port\}',"$port"
                    $diag = Start-Process "$root/engines/$($entry.executable)" -ArgumentList $arguments -NoNewWindow -PassThru
                    if (!$diag.WaitForExit(20000)) { $diag.Kill($true) }
                } finally { Pop-Location }
                throw "Service $port did not start"
            }
            Start-Sleep 2
        }
        $listener = Get-NetTCPConnection -LocalPort $port -State Listen
        $path = (Get-Process -Id $listener.OwningProcess).Path
        if ($listener.LocalAddress -ne '127.0.0.1' -or !$path.StartsWith([IO.Path]::GetFullPath($root)+'\', [StringComparison]::OrdinalIgnoreCase)) {
            throw "Unexpected listener $port $path"
        }
        "Verified $port $path"
    }
    if (!$p.MainWindowHandle -or !$p.Responding) { throw 'Desktop window not responsive' }
    $probe = Invoke-RestMethod http://127.0.0.1:8100/api/runtime/probe
    if ($probe.sum_squares -ne 14) { throw 'Python calculation failed' }
    $schema = Invoke-RestMethod http://127.0.0.1:8100/openapi.json
    if ($schema.paths.'/api/code/execute') { throw 'Unmanaged Python' }
    $snapshot = Invoke-RestMethod http://127.0.0.1:8200/api/resources/snapshot
    if (!$snapshot) { throw 'Rust snapshot failed' }
    $body = @{ dataset_path = "$root/Data/orders.csv" } | ConvertTo-Json
    $profile = Invoke-RestMethod http://127.0.0.1:8300/api/profiling/profile -Method Post -ContentType application/json -Body $body
    $profile | ConvertTo-Json -Depth 4
    if (@($profile.row_count)[0] -ne 10) { throw 'R CSV profile failed' }
    $files = Get-ChildItem $env:DOTNET_BUNDLE_EXTRACT_BASE_DIR -Recurse -File
    foreach ($name in 'workbench.js','ideData.js','ideEditor.js','index.html','workbench.css','blazor.webview.js') {
        if ($name -notin $files.Name) { throw "Missing asset $name" }
    }
} finally {
    if (!$p.HasExited) { $null = $p.CloseMainWindow() }
}
