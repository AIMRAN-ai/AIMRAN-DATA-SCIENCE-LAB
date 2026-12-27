# Profile compatibility runs entirely in the worker, before user code.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidatePattern('\A[a-z0-9][a-z0-9-]{0,39}\z')][string]$Name,
    [Parameter(Mandatory)][string]$Code
)
$ErrorActionPreference = 'Stop'
$lab = Join-Path $env:LOCALAPPDATA 'Aimran Lab\Runtimes'
$broker = Join-Path $lab 'tools\worker\LabBroker.exe'
$bootstrap = @"
import importlib.util
import sys

# Windows denies the NUL device to these containers. dill probes file handle
# types during import. Use a disposable profile-local file for that probe alone.
if importlib.util.find_spec("dill") and importlib.util.find_spec("torch"):
    import os
    import tempfile

    original = os.devnull
    try:
        with tempfile.NamedTemporaryFile(delete_on_close=False) as probe:
            os.devnull = probe.name
            import dill
            dill.extend(use_dill=False)
    finally:
        os.devnull = original

# ydata-profiling 4.12 uses the removed pkg_resources API for version lookup.
# Supply only that API during its import. Keep the alias out of unrelated imports.
if importlib.util.find_spec("ydata_profiling") and not importlib.util.find_spec("pkg_resources"):
    import importlib.metadata
    import types

    versions = types.ModuleType("pkg_resources")
    versions.get_distribution = importlib.metadata.distribution
    sys.modules["pkg_resources"] = versions
    try:
        import ydata_profiling
    finally:
        sys.modules.pop("pkg_resources", None)

code = sys.argv.pop(1)
exec(compile(code, "<profile>", "exec"), vars(sys.modules["__main__"]))
"@
& $broker "profile-$Name" -c $bootstrap $Code
if ($LASTEXITCODE) { throw "Isolated profile $Name returned $LASTEXITCODE" }
