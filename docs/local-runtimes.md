# Isolated Windows runtimes

Use PowerShell 7 from the repository root. The managed desktop launcher starts the three services. Start the desktop before the web host when using both. The web host can render without the engines.

```powershell
$lab = Join-Path $env:LOCALAPPDATA 'Aimran Lab\Runtimes'
$broker = Join-Path $lab 'tools\worker\LabBroker.exe'
& $broker platform -c "import sys; print(sys.version)"
.\sandbox\Invoke-LabProfile.ps1 -Name ai-analytics -Code "import polars; print(polars.__version__)"
& .\sandbox\Invoke-LabPlatform.ps1 version
```

| Workload | Windows AppContainer profile suffix | Client entry point |
| --- | --- | --- |
| Python AI | `python` | http://127.0.0.1:8100/health |
| Rust resource engine | `rust` | http://127.0.0.1:8200/health |
| R statistics | `r` | http://127.0.0.1:8300/health |
| Platform Python | `platform` | LabBroker platform |
| Optional Python stacks | `profile-ai-analytics`, `profile-ai-torch`, `profile-ai-tensorflow`, `profile-ai-tracking`, `profile-ai-profiling` | LabBroker profile-… |

Use the profile launcher for optional frameworks. For Torch it provides a private temporary file while dill probes file types, then immediately restores the normal device setting. Direct low-level invocation of the Torch interpreter can fail because AppContainer denies access to the NUL device. For ydata-profiling 4.12.2 without pkg_resources, the launcher supplies the version lookup through importlib.metadata during import. Neither workaround changes installed libraries.

```powershell
.\sandbox\Invoke-LabProfile.ps1 -Name ai-torch -Code "import torch; print(torch.tensor([2,3]).sum().item())"
```

## Trust boundaries

Each workload runs under a different Windows AppContainer identity named `Aimran.Lab.v1.<suffix>`. Only its own snapshot and environment receive that identity's read and execute permission. Profiles using the same Python version share read-only base interpreter files. Packages imported together can affect each other in memory. Use different profiles for mutually untrusted workloads. The main app, broker, publisher, launch tools and Windows remain trusted.

LabBox creates a suspended child, checks its container SID and job membership, then resumes it. A job limits the worker tree to 12 processes, 3 GiB committed memory and 50% CPU. Closing the job terminates the worker tree. AppContainer local storage is private to the identity, persists across runs and has no additional disk quota. A compromised worker can corrupt its own scratch data, exhaust shared resources, misreport results or exploit a flaw in the host or OS. For hostile workloads requiring a separate kernel, use a disposable VM with no host shares, credentials or network.

The engine workers receive only standard I/O pipes, a reduced environment and no network capabilities. Only the broker listens on IPv4 loopback. It serializes calls, restricts paths, rejects browser origins, limits body sizes and expects JSON. Other local host processes may call the loopback API. Treat returned data as untrusted. Arbitrary code and live package mutation endpoints are disabled. R uses a free session drive letter pointing to the private R installation to support Windows path expansion. Forced shutdown can leave this mapping until sign-out.



## Datasets and scripts

The engines cannot freely open the host's projects, secrets or data. Select an individual file for each worker that needs it. Use the returned path as the dataset path. This makes a read-only copy that remains available to that worker. Do not copy sensitive data to an untrusted profile.

```powershell
$copy = .\sandbox\Import-LabInput.ps1 -Id python -File .\sample.csv
$body = @{ dataset_path = $copy } | ConvertTo-Json
Invoke-RestMethod http://127.0.0.1:8100/api/profiling/profile -Method Post -ContentType application/json -Body $body
```

The offline platform command copies only `cli.py` and Python modules from `src` to a new snapshot. Commands requiring network access, arbitrary host output paths, interactive stdin or additional project resources can fail. Brokered Python commands have a 30-minute deadline and an 8 MiB limit on each output stream. Engine requests have a 90-second broker deadline and an 8 MiB request limit.

## Private interpreter entry points

On Windows, [Enable-PrivateLaunch.ps1](../sandbox/Enable-PrivateLaunch.ps1) provisions native launchers at the lab's private base and virtual environment `python.exe` and `pythonw.exe` paths, and at R's `bin\R.exe`, `bin\Rscript.exe` and x64 R, Rscript and Rterm paths. Each direct invocation re-enters the appropriate AppContainer before loading CPython or starting the native R program. Broker-started processes reuse the existing container. The two Python bases have their own identities separate from virtual environments. Direct Python uses isolated mode and suppresses bytecode writes. Direct R uses vanilla startup. Scripts, files and services outside the container may be inaccessible.

```powershell
& "$lab\platform\Scripts\python.exe" -c "import sys; print(sys.prefix)"
& "$lab\R\4.6.2\bin\Rscript.exe" -e "print(2 + 3)"
```

This is an application-scoped control. System interpreters, Windows Store aliases, IDEs pointing elsewhere, GUI tools such as Rgui, manual invocations of native backup files, external pip, uv, cargo and build systems are outside this policy. An account with write access to the installation can change it. The guarded entry points do not provide machine-wide application control. Never use original binaries to run untrusted packages. R and Rust dependency changes still require reviewed builds. Host pip and cargo actions in the isolated app remain disabled.

## Add a dependency or framework

Use [New-LabProfile.ps1](../scripts/New-LabProfile.ps1) for each Python package or compatible workload. With no name it generates a fresh profile and prints the launch command. Use separate invocations for independent packages. Transitive dependencies share the requesting package's container so imports work. Pin one `package==version` per line in a requirements file when packages need to import one another. Each new profile includes `packaging` for verification.

```powershell
.\scripts\New-LabProfile.ps1 -Package 'python-dateutil==2.9.0.post0'
.\scripts\New-LabProfile.ps1 -Name analysis-v1 -Requirements .\analysis-requirements.txt
.\sandbox\Invoke-LabProfile.ps1 -Name analysis-v1 -Code "import sys; print(sys.executable)"
```

The installer reserves a fresh directory and starts the selected private CPython 3.12.16 or 3.14.6 in a unique installation AppContainer with site startup disabled. It uses the interpreter's bundled pip wheel. A trusted .NET relay restricts downloads to public PyPI indexes, wheel metadata and wheels over HTTPS without redirects. Package code never runs in the relay. There is no general network capability in the installer. The profiling stack also uses the existing local htmlmin wheel. The relay closes the download channel before the offline installation step. Source builds, custom indexes, direct URLs and nested requirements are disabled.

The worker hashes downloaded wheels, performs a hash-checked offline installation into its private scratch directory and streams regular files to the relay. The relay confines package files to a fresh site-packages tree. It accepts at most 4 GiB of downloads, 6 GiB of installed files and 250,000 files per request. The hash records the artifact selected during this installation. It cannot establish publisher trust. Profile launchers are provisioned separately and the dependency check runs under the runtime identity before the host writes `READY`. A failed installation remains inactive. Use a new name on retry. Retain previous working profiles for rollback.

[Install-LabFrameworks.ps1](../scripts/Install-LabFrameworks.ps1) provisions the TensorFlow, Torch, analytics, tracking and profiling workloads using the same installer. Existing profiles are preserved. The package relay uses pip's internal session adapter, so verify both Python versions when updating the bundled pip release.

## Deploy and update

Start from the managed Windows installation under `%LOCALAPPDATA%\Aimran Lab\Runtimes` with private CPython 3.12.16 and 3.14.6, the AI and platform environments, R 4.6.2 and its library. Build the repository Rust engine with its lockfile and the private target directory `$lab\rust\target` so the debug executable includes pipe transport. Build the .NET solution with the .NET 10 SDK and installed MAUI workload. Exit both hosts before replacing launch tools. Use the same Windows account that runs the apps.

```powershell
.\sandbox\Build.ps1   # requires MSVC x64 and .NET 10
.\sandbox\Initialize-LabAccess.ps1
$version = .\sandbox\Stage-Engines.ps1
.\sandbox\Test-Engines.ps1 -Version $version
.\sandbox\Enable-LabIsolation.ps1 -Version $version
.\sandbox\Enable-PrivateLaunch.ps1
```

Close the apps and stop managed engines before replacing their launchers. Python originals are stored in hash-verified compressed backups under `tools\originals`. R front ends require adjacent `.lab-original` files. Keep the `.lab` settings alongside the new launchers. Reapply the private launch step after a runtime upgrade and check the selected CPython DLL and R version before use.

The activation script expects a managed manifest, checks its replacement against the tested manifest digest, creates the isolation marker and atomically switches manifests. The digest covers the launch configuration only. Protect the installation and build tools against host-side changes. The old manifest is saved in `engines\versions\<version>\previous.json`. The first backup can contain unrestricted commands. Never remove the isolation marker or restore unrestricted launchers to recover from a failed worker. Republish a known-good revision and repeat the validation gates.

After activation, [Publish-LabEngines.ps1](../scripts/Publish-LabEngines.ps1) stages, tests and activates an updated engine snapshot. It expects the Rust binary to be built already. Restart the hosts after publishing. Run the following checks after startup.

```powershell
.\scripts\Test-LabRuntimes.ps1
.\sandbox\Test-InstallPolicy.ps1
.\sandbox\Test-PrivateLaunch.ps1
.\sandbox\Test-EngineData.ps1
.\sandbox\Test-Frameworks.ps1
.\sandbox\Test-Access.ps1 -Profile python
.\sandbox\Test-Access.ps1 -Profile profile-ai-torch
```

The runtime checks inspect package requirements, profile lock digests, broker listener ownership and health. Use `-SkipHealth` with the apps closed. The access probe checks scratch writes, denial of installation writes and denial of reads from a host-only file and a different environment. These checks detect regressions. They cannot establish that a package is safe.
