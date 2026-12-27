# Exercise the control API within the existing platform AppContainer.
# Stage only Python sources. Never load the project .env or a saved model registry.
param([switch]$MetricsOnly)
. "$PSScriptRoot\Access.ps1"
$repo = Split-Path $PSScriptRoot
$folder = Join-Path $lab ('engines\versions\'+[guid]::NewGuid().ToString('N')+'\platform')
New-Item -ItemType Directory -Path $folder -Force | Out-Null
Copy-Item -LiteralPath "$repo\worker.py" -Destination $folder
foreach ($source in Get-ChildItem -LiteralPath "$repo\src" -Filter '*.py' -File -Recurse) {
    if ($source.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'Unexpected link in source tree' }
    $relative = [IO.Path]::GetRelativePath($repo,$source.FullName)
    if (!$relative.StartsWith('src\')) { throw 'Unexpected path in source tree' }
    $dest = Join-Path $folder $relative
    [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($dest)) | Out-Null
    [IO.File]::Copy($source.FullName,$dest)
}
$sid=Get-LabSid platform
Grant-LabRead $folder $sid
# Per-run logs and temporary registry only. Never grant write access to source or runtime.
$scratch = Join-Path $lab ('work\platform-test-'+[guid]::NewGuid().ToString('N'))
$dir = New-Item -ItemType Directory -Path $scratch
$acl = Get-Acl -LiteralPath $dir.FullName
$acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new($sid,'Read,Write','ContainerInherit,ObjectInherit','None','Allow'))
$acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new($sid,'Traverse','ContainerInherit','None','Allow'))
Set-Acl -LiteralPath $dir.FullName -AclObject $acl
$code = @'
import os, secrets, sys
sys.path.insert(0,sys.argv[1])
os.chdir(sys.argv[2])
if sys.argv[3] == 'True':
    import runpy
    monitor = runpy.run_path(os.path.join(sys.argv[1], 'src', 'monitoring', 'performance.py'))['system_monitor']
    sample = monitor.collect_system_metrics()
    assert sample['memory_percent'] is not None and sample['cpu_percent'] is not None
    print('Isolated metrics passed. Disk available:', sample['disk_percent'] is not None, flush=True)
    sys.exit(0)
os.environ['ADMIN_PASSWORD'] = secrets.token_urlsafe(32)
os.environ['SECRET_KEY'] = secrets.token_urlsafe(48)
from fastapi.testclient import TestClient
from src.api.main import app, auth_manager
access, refresh, user = auth_manager.login("admin", os.environ["ADMIN_PASSWORD"])
assert auth_manager.get_user_from_token(access) is user
assert auth_manager.refresh_access_token(refresh)
assert auth_manager.refresh_access_token(refresh) is None
print("Control login and one-time refresh passed", flush=True)
with TestClient(app) as client:
    for route, key in [('/', 'name'), ('/health', 'status'), ('/status','api')]:
        result = client.get(route)
        assert result.status_code == 200, (route, result.status_code)
        value = result.json()
        assert key in value, route
        print(route, result.status_code, value[key], flush=True)
        if route == '/health':
            print("celery_worker_connected",value.get("celery_worker_connected"),flush=True)
'@
& "$bin\LabBroker.exe" platform -c $code $folder $scratch ($MetricsOnly.ToString())
if ($LASTEXITCODE) { throw "Isolated API smoke test failed with exit code $LASTEXITCODE" }
