<div align="center">

<img src="https://capsule-render.vercel.app/api?type=waving&color=0:0d1117,25:161b22,50:1f6feb,75:58a6ff,100:79c0ff&height=240&section=header&text=AIMRAN%20Data%20Science%20Lab&fontSize=42&fontColor=ffffff&animation=fadeIn&fontAlignY=40" width="100%" alt="AIMRAN Data Science Lab" />

[![Windows x64](https://img.shields.io/badge/Windows_Offline_ZIP-2.0.1-1f6feb?style=for-the-badge)](https://github.com/AIMRAN-ai/AIMRAN-DATA-SCIENCE-LAB/releases/tag/v2.0.1)
[![.NET](https://img.shields.io/badge/.NET_10-512BD4?style=for-the-badge&logo=dotnet&logoColor=white)](https://dotnet.microsoft.com)
[![Blazor](https://img.shields.io/badge/Blazor-512BD4?style=for-the-badge&logo=blazor&logoColor=white)](AIMRAN%20Data%20Science%20Lab/AimranDataScienceLab.Web)
[![Python](https://img.shields.io/badge/Python_3.12-3776AB?style=for-the-badge&logo=python&logoColor=white)](AIMRAN%20Data%20Science%20Lab/ai-engine/MODEL_API.md)
[![License](https://img.shields.io/badge/MIT-238636?style=for-the-badge)](LICENSE)

**Explore a dataset, inspect its trends and train a reusable model from a local workspace.**

[First launch](#first-launch) · [Let AI work in the lab](#let-ai-work-in-the-lab) · [Run from source](#run-from-source) · [Architecture](ARCHITECTURE.md) · [Model API](AIMRAN%20Data%20Science%20Lab/ai-engine/MODEL_API.md) · [Version guide](docs/versions/README.md)

</div>

[![Windows workbench in Navy with the Python editor, project explorer and Daily orders chart](docs/images/windows-workbench.png)](docs/images/windows-workbench.png)

## First launch

**[Download the offline Windows x64 ZIP](https://github.com/AIMRAN-ai/AIMRAN-DATA-SCIENCE-LAB/releases/download/v2.0.1/AIMRAN-2.0.1-Windows-x64-Offline.zip)** from [v2.0.1](https://github.com/AIMRAN-ai/AIMRAN-DATA-SCIENCE-LAB/releases/tag/v2.0.1). Choose this file on the release page. GitHub's automatic **Source code** archives contain only the project files.

1. On Windows 11 x64 with Microsoft Edge WebView2, select **Extract All**. Choose a short, writable location such as `C:\Lab`.
2. Open the extracted **AIMRAN** folder and double-click **AIMRAN.exe**. Keep its neighboring folders in place.
3. Open **Runtimes** and allow up to three minutes for the first launch. FastAPI, Python, Rust and R should show **Ready**.
4. Choose **Open Dataset** and select `Data\orders.csv` for a ten-row sample. For the 21-day chart shown above, open **Explorer → Examples → Daily orders**.

The ZIP includes the .NET desktop runtime, Windows App SDK, Python 3.12 with NumPy, pandas, scikit-learn and plotting libraries, R with Plumber and ggplot2, and the compiled Rust resource monitor. No package installation, administrator access or internet connection is required for the bundled services.

The executable is unsigned. Compare the ZIP's checksum with [SHA256SUMS.txt](https://github.com/AIMRAN-ai/AIMRAN-DATA-SCIENCE-LAB/releases/download/v2.0.1/SHA256SUMS.txt) before opening it.

```powershell
Get-FileHash .\AIMRAN-2.0.1-Windows-x64-Offline.zip -Algorithm SHA256
```


<details>
<summary>See the Windows 2.0.0 launch window</summary>

![Windows release showing the editor and explorer in a compact window](docs/images/desktop-launch.jpg)

In compact windows, select the **Daily orders** tab beside **orders.py** to see the chart. The wide view above shows both panes together.

</details>

### What stays local

- The desktop stores accounts in the Windows profile. The bundled services use `work` for private runtime files. Save local inputs under `Data` for the model API. Back up these folders before replacing the app.
- The engines listen on loopback ports 8100, 8200 and 8300. Use a trusted computer. Managed mode disables arbitrary code execution and package changes. The portable Rust service exposes resource monitoring only. An existing isolated installation takes precedence.
- If an indicator stays offline, close other copies of the lab, check the ports and re-extract the whole ZIP into a writable folder. The **Versions** folder lists the packaged dependencies.
- The standalone web platform, cloud integrations and optional GPU frameworks have separate requirements. See [account setup](AIMRAN%20Data%20Science%20Lab/Documentation/Local-accounts-and-runtimes.md) and [runtime operations](docs/local-runtimes.md).

### Rebuild the offline ZIP

From **Actions → Windows with bundled engines → Run workflow**, choose the release source. The [workflow](.github/workflows/windows-offline.yml) builds the client with `PortableEngines=true`, compiles Rust from the lockfile and assembles Python and R on a clean Windows runner. The [smoke test](scripts/portable/Test.ps1) extracts the ZIP and checks all three services. Then an [ordinary Windows user](scripts/portable/Use.ps1) works in the app, from the first sign-in to a restart, before the **windows-offline** artifact becomes available. The **windows-pictures** artifact shows each step. The normal desktop publish command below builds just the client.


## Let AI work in the lab

Select **AI chat** at the top of the workbench and ask for what you want, with Ollama on your own computer or with your Claude, OpenAI or Gemini key. Or connect Codex, OpenCode, Claude Code, Cursor or VS Code on the **AI control** page and give them the task in their own window. **Marketplace** adds AI tool servers, Python packages and models.

AI can load, clean and chart data, train and test models, and manage experiments and files. It waits for your approval before it trains, installs, runs code or deletes. [See how to set it up and what it may do](docs/ai-control.md).

The 2.0.1 download doesn't have this yet. Run the lab from source, as below, until the next release.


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
