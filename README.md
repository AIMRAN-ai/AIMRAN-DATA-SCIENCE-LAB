<div align="center">

<img src="https://capsule-render.vercel.app/api?type=waving&color=0:0d1117,25:161b22,50:1f6feb,75:58a6ff,100:79c0ff&height=240&section=header&text=AIMRAN%20Data%20Science%20Lab&fontSize=42&fontColor=ffffff&animation=fadeIn&fontAlignY=40" width="100%" alt="AIMRAN Data Science Lab" />

[![Windows x64](https://img.shields.io/badge/Download_Windows_x64-2.0.0-1f6feb?style=for-the-badge)](https://github.com/AIMRAN-ai/AIMRAN-DATA-SCIENCE-LAB/releases/tag/v2.0.0)
[![.NET](https://img.shields.io/badge/.NET_10-512BD4?style=for-the-badge&logo=dotnet&logoColor=white)](https://dotnet.microsoft.com)
[![Blazor](https://img.shields.io/badge/Blazor-512BD4?style=for-the-badge&logo=blazor&logoColor=white)](AIMRAN%20Data%20Science%20Lab/AimranDataScienceLab.Web)
[![Python](https://img.shields.io/badge/Python_3.12-3776AB?style=for-the-badge&logo=python&logoColor=white)](AIMRAN%20Data%20Science%20Lab/ai-engine/MODEL_API.md)
[![License](https://img.shields.io/badge/MIT-238636?style=for-the-badge)](LICENSE)

**Explore a dataset, inspect its trends and train a reusable model from a local workspace.**

[First launch](#first-launch) · [Run from source](#run-from-source) · [Architecture](ARCHITECTURE.md) · [Model API](AIMRAN%20Data%20Science%20Lab/ai-engine/MODEL_API.md) · [Version guide](docs/versions/README.md)

</div>

[![Windows workbench in Navy with the Python editor, project explorer and Daily orders chart](docs/images/windows-workbench.png)](docs/images/windows-workbench.png)

## First launch

1. Download the **Windows x64 executable** and **SHA256SUMS.txt** from [v2.0.0](https://github.com/AIMRAN-ai/AIMRAN-DATA-SCIENCE-LAB/releases/tag/v2.0.0). Save the executable in a writable folder on Windows 11 with WebView2 installed.
2. In PowerShell, run `Get-FileHash .\AIMRAN-Data-Science-Lab-2.0.0-win-x64.exe -Algorithm SHA256` and compare the full hash with the checksum file.
3. Launch the app. In **Explorer → Examples**, open **Daily orders** and select **View example CSV**. Compare the 21 daily values with the orange three-day average. The sample totals **6,710** orders and peaks at **462**.
4. Use **Open Dataset** for your own data. Open **Runtimes** to check service availability before running code or training a model.

<details>
<summary>See the Windows 2.0.0 launch window</summary>

![Windows release showing the editor and explorer in a compact window](docs/images/desktop-launch.jpg)

In compact windows, select the **Daily orders** tab beside **orders.py** to see the chart. The wide view above shows both panes together.

</details>

The executable is unsigned. The desktop download includes .NET and the Windows App SDK. Python, Rust and R services are separate. Guest mode provides a local preview. See [account setup](AIMRAN%20Data%20Science%20Lab/Documentation/Local-accounts-and-runtimes.md) for administrator enrollment and [runtime operations](docs/local-runtimes.md) for managed installations.

## Run from source

Clone the repository and run the following commands from its root in PowerShell.

```powershell
git clone https://github.com/AIMRAN-ai/AIMRAN-DATA-SCIENCE-LAB.git
cd AIMRAN-DATA-SCIENCE-LAB
$lab = "AIMRAN Data Science Lab"
```

### 🌐 Blazor web workspace

With a .NET 10 compatible SDK, start the local host and open the loopback URL printed by the command.

```powershell
dotnet run --project "$lab/AimranDataScienceLab.Web" --no-launch-profile --urls http://127.0.0.1:5080
```

### 🧪 Train and re-open a model

Use Python 3.12 in a separate terminal. The Iris demo exercises training, evaluation and prediction. The API stores fitted pipelines under `~/.aimran/models` by default. Set `AIMRAN_MODEL_DIR` to change that location.

```powershell
cd "AIMRAN Data Science Lab/ai-engine"
py -3.12 -m venv .venv
.\.venv\Scripts\python -m pip install -r requirements-models.txt
.\.venv\Scripts\python -m unittest discover -s tests -v
.\.venv\Scripts\python iris_demo.py
$env:AIMRAN_MANAGED = "1"
.\.venv\Scripts\python -m uvicorn main:app --host 127.0.0.1 --port 8100
```

Open [the API schema](http://127.0.0.1:8100/docs) for request examples. Keep the service on loopback and use only trusted local data. Managed mode restricts code and package routes. It does not provide OS isolation.

### 🪟 Build the Windows application

Install the MAUI Windows workload and Windows SDK first. Run from the repository root.

```powershell
dotnet test "$lab/AimranDataScienceLab.Engine.Tests"
dotnet publish "$lab/$lab.csproj" -c Release -r win-x64 -p:PublishReadyToRun=false -o publish/windows
```

## 🏗️ Architecture

```mermaid
flowchart TD
    Desktop["Windows · MAUI Hybrid"] --> Shared["Shared Razor workbench"]
    Web["Blazor web host"] --> Shared
    Shared --> Local["Local workspace and SQLite"]
    Shared --> Gateway[".NET gateway"]
    Gateway --> Python["Python · 8100"]
    Gateway --> Rust["Rust · 8200"]
    Gateway --> R["R · 8300"]
    Python --> Store["Fitted scikit-learn pipelines"]
```

| Area | Start here |
| --- | --- |
| Windows and web | [Shared components](AIMRAN%20Data%20Science%20Lab/AimranDataScienceLab.Shared/Components) and [gateway clients](AIMRAN%20Data%20Science%20Lab/AimranDataScienceLab.Gateway/Clients) |
| Engine services | [Python models](AIMRAN%20Data%20Science%20Lab/ai-engine/MODEL_API.md), [Rust resource monitor](AIMRAN%20Data%20Science%20Lab/rust-engine) and [R statistics](AIMRAN%20Data%20Science%20Lab/r-engine) |
| Standalone Python platform | [CLI](cli.py), [FastAPI](src/api/main.py), [pipelines](pipelines) and [tests](tests) |
| Project references | [Documentation](docs/index.md), [version map](docs/versions/map.json) and [contributing](CONTRIBUTING.md) |

The desktop release number applies to the Windows app. The Python platform, web host and architecture plans have [independent versions](docs/versions/README.md).

<div align="center">

[MIT License](LICENSE) · Abdullah Imran · [Report an issue](https://github.com/AIMRAN-ai/AIMRAN-DATA-SCIENCE-LAB/issues)

<img src="https://capsule-render.vercel.app/api?type=waving&color=0:0d1117,50:1f6feb,100:79c0ff&height=90&section=footer" width="100%" alt="" />
</div>
