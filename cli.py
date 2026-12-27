"""
Aimran Data Science Lab — CLI
Run with: python cli.py <command> [options]
"""

import json
import logging
import subprocess
import sys
import threading
import time
from pathlib import Path

import click
from tabulate import tabulate

from src.health_check import health_manager

# Windows consoles default to cp1252 and crash on emoji output; force UTF-8.
for _stream in (sys.stdout, sys.stderr):
    if hasattr(_stream, "reconfigure"):
        _stream.reconfigure(encoding="utf-8", errors="replace")

logging.basicConfig(level=logging.WARNING)
logger = logging.getLogger(__name__)

API_BASE = "http://localhost:8000"
PLATFORM_VERSION = "1.0.0"


# ── helpers ──────────────────────────────────────────────────────────────────


def _api_get(path: str, timeout: int = 8):
    import requests as _req

    return _req.get(f"{API_BASE}{path}", timeout=timeout)


def _api_post(path: str, payload: dict, timeout: int = 60):
    import requests as _req

    return _req.post(f"{API_BASE}{path}", json=payload, timeout=timeout)


def _connection_error(cmd_name: str):
    click.secho(
        f"❌ Cannot reach API at {API_BASE}. " "Start the server with:  python cli.py serve",
        fg="red",
    )


# ════════════════════════════════════════════════════════════════════════════
#  CLI GROUP
# ════════════════════════════════════════════════════════════════════════════


@click.group()
def cli():
    """🔬 Aimran Data Science Lab — Command Line Interface"""
    pass


# ── version ──────────────────────────────────────────────────────────────────


@cli.command()
def version():
    """Show platform version information."""
    import platform as _plat

    rows = [
        ["Platform", f"Aimran Data Science Lab v{PLATFORM_VERSION}"],
        ["Python", sys.version.split()[0]],
        ["OS", f"{_plat.system()} {_plat.release()}"],
        ["Architecture", _plat.machine()],
    ]
    click.secho("\n🔬 Aimran Data Science Lab", fg="cyan", bold=True)
    click.echo(tabulate(rows, tablefmt="rounded_outline"))


# ── health ───────────────────────────────────────────────────────────────────


@cli.command()
@click.option("--quick", is_flag=True, help="Quick single-endpoint check only")
def health(quick):
    """Comprehensive (or quick) system health check."""
    if quick:
        click.secho("🏥 Quick Health Check…", fg="cyan")
        try:
            r = _api_get("/health")
            if r.status_code == 200:
                click.secho("✅ API is healthy", fg="green")
            else:
                click.secho(f"⚠️  API returned HTTP {r.status_code}", fg="yellow")
        except Exception:
            _connection_error("health")
        return

    click.secho("🔍 Running comprehensive diagnostics…\n", fg="cyan")
    report = health_manager.full_report()
    checks = report["checks"]

    click.secho("📊 System Resources:", bold=True)
    rows = []
    for label, key in [("CPU", None), ("Memory", None), ("Disk", "disk")]:
        if key:
            c = checks[key]
            status_icon = "✅" if c["status"] == "ok" else "⚠️"
            usage = c.get("detail", c["status"])
            rows.append([label, usage, status_icon])

    click.echo(tabulate(rows, headers=["Resource", "Usage", "Status"], tablefmt="rounded_outline"))

    click.secho("\n🔌 Service Connectivity:", bold=True)
    svc_rows = []
    for label, key in [("Redis", "redis"), ("Database", "database"), ("API", "api")]:
        c = checks.get(key, {})
        status_icon = "✅" if c.get("status") == "ok" else "❌"
        detail = c.get("detail", c.get("status", "unknown"))
        latency = c.get("latency_ms")
        detail_str = f"{detail}  ({latency}ms)" if latency is not None else detail
        svc_rows.append([label, detail_str, status_icon])
    click.echo(
        tabulate(svc_rows, headers=["Service", "Detail", "Status"], tablefmt="rounded_outline")
    )

    click.secho("\n📦 Model Registry:", bold=True)
    mc = checks.get("model_registry", {})
    models = mc.get("models", [])
    if models:
        for m in models:
            click.secho(f"  • {m}", fg="cyan")
    else:
        click.secho("  (no models registered)", fg="yellow")

    overall = report["overall"]
    colour = "green" if overall == "healthy" else "yellow"
    click.secho(
        f"\n{'✅' if overall == 'healthy' else '⚠️'} Overall: {overall.upper()}",
        fg=colour,
        bold=True,
    )


# ── status ───────────────────────────────────────────────────────────────────


@cli.command()
@click.option(
    "--format",
    "fmt",
    type=click.Choice(["json", "table"]),
    default="table",
    help="Output format",
)
def status(fmt):
    """Show system status."""
    click.secho("📡 Fetching system status…\n", fg="cyan")
    try:
        r = _api_get("/status")
        data = r.json()
        if fmt == "json":
            click.echo(json.dumps(data, indent=2))
        else:
            sys_d = data.get("system", {})
            rows = [
                ["CPU", f"{sys_d.get('cpu_percent', 'N/A')}%"],
                ["Memory", f"{sys_d.get('memory_mb', 'N/A')} MB"],
                ["Processes", sys_d.get("processes", "N/A")],
            ]
            click.echo(tabulate(rows, headers=["Metric", "Value"], tablefmt="rounded_outline"))
            async_flag = "Yes" if sys_d.get("async_capable") else "No"
            click.secho(f"\nAsync capable: {async_flag}", fg="green")
    except Exception:
        _connection_error("status")


# ── explore ──────────────────────────────────────────────────────────────────


@cli.command()
@click.option("--file", "filepath", required=True, help="Path to CSV/Parquet file")
@click.option("--rows", type=int, default=5, help="Number of rows to preview")
def explore(filepath, rows):
    """Explore a data file (CSV or Parquet)."""
    import pandas as pd

    path = Path(filepath)
    if not path.exists():
        click.secho(f"❌ File not found: {filepath}", fg="red")
        sys.exit(1)

    click.secho(f"\n📊 Exploring: {filepath}\n", fg="cyan", bold=True)

    try:
        df = pd.read_parquet(path) if path.suffix == ".parquet" else pd.read_csv(path)
    except Exception as exc:
        click.secho(f"❌ Failed to load file: {exc}", fg="red")
        sys.exit(1)

    summary = [
        ["Rows", f"{len(df):,}"],
        ["Columns", len(df.columns)],
        ["Memory", f"{df.memory_usage(deep=True).sum() / 1024**2:.2f} MB"],
        ["Dtypes", ", ".join(df.dtypes.astype(str).unique())],
    ]
    click.echo(tabulate(summary, headers=["Metric", "Value"], tablefmt="rounded_outline"))

    click.secho(f"\n📋 First {rows} rows:", bold=True)
    click.echo(df.head(rows).to_string())

    # Column types
    click.secho("\n🗂️  Column types:", bold=True)
    type_rows = [(c, str(df[c].dtype), df[c].nunique()) for c in df.columns]
    click.echo(
        tabulate(type_rows, headers=["Column", "Type", "Unique"], tablefmt="rounded_outline")
    )

    # Missing values
    missing = df.isnull().sum()
    if missing.sum() > 0:
        click.secho("\n⚠️  Missing values:", fg="yellow", bold=True)
        miss_rows = [
            (c, int(cnt), f"{cnt/len(df)*100:.1f}%") for c, cnt in missing[missing > 0].items()
        ]
        click.echo(
            tabulate(miss_rows, headers=["Column", "Count", "%"], tablefmt="rounded_outline")
        )
    else:
        click.secho("\n✅ No missing values", fg="green")

    # Basic stats for numeric cols
    import numpy as np

    num_cols = df.select_dtypes(include=np.number).columns
    if len(num_cols):
        click.secho("\n📈 Numeric summary:", bold=True)
        click.echo(df[num_cols].describe().to_string())


# ── serve ────────────────────────────────────────────────────────────────────


@cli.command()
@click.option("--host", default="0.0.0.0", show_default=True, help="Bind host")
@click.option("--port", default=8000, show_default=True, type=int, help="Bind port")
@click.option("--workers", default=4, show_default=True, type=int, help="Worker count")
@click.option("--reload", "hot_reload", is_flag=True, help="Enable hot reload (dev mode)")
def serve(host, port, workers, hot_reload):
    """Start the FastAPI server with Uvicorn."""
    click.secho(
        f"🚀 Starting API server on http://{host}:{port}  (workers={workers})\n",
        fg="cyan",
        bold=True,
    )
    cmd = [
        "uvicorn",
        "src.api.main:app",
        "--host",
        host,
        "--port",
        str(port),
        "--workers",
        str(workers),
    ]
    if hot_reload:
        cmd.append("--reload")
        click.secho("♻️  Hot-reload enabled", fg="yellow")
    try:
        subprocess.run(cmd)
    except KeyboardInterrupt:
        click.secho("\n⏹️  Server stopped", fg="yellow")
    except FileNotFoundError:
        click.secho("❌ uvicorn not found. Install with: pip install uvicorn", fg="red")


# ── serve-grpc ────────────────────────────────────────────────────────────────


@cli.command("serve-grpc")
@click.option("--port", default=50051, show_default=True, type=int, help="gRPC listen port")
@click.option("--workers", default=10, show_default=True, type=int, help="Thread pool size")
def serve_grpc(port, workers):
    """Start the gRPC server (ServiceRegistry, ServiceBroker, ServiceHeartbeat)."""
    try:
        from src.multi_language.grpc_server import GrpcServer
    except ImportError as exc:
        click.secho(f"❌ {exc}", fg="red")
        sys.exit(1)
    server = GrpcServer(port=port, max_workers=workers)
    server.start()
    click.secho(f"🛰️  gRPC server listening on port {port}", fg="green", bold=True)
    click.echo("   Services: ServiceRegistry, ServiceBroker, ServiceHeartbeat\n")
    try:
        server.serve()
    except KeyboardInterrupt:
        server.stop()
        click.secho("\n⏹️  gRPC server stopped", fg="yellow")


# ── dashboard ────────────────────────────────────────────────────────────────


@cli.command()
def dashboard():
    """Launch the Streamlit dashboard."""
    click.secho("📊 Starting Streamlit dashboard…\n", fg="cyan")
    try:
        subprocess.run(["streamlit", "run", "ui/dashboard.py"])
    except FileNotFoundError:
        click.secho("❌ Streamlit not found. Install with: pip install streamlit", fg="red")
    except KeyboardInterrupt:
        click.secho("\n⏹️  Dashboard stopped", fg="yellow")


# ── test ─────────────────────────────────────────────────────────────────────


@cli.command()
@click.option("--test", "test_path", default=None, help="Specific test file or directory")
@click.option("--verbose", "-v", is_flag=True, help="Verbose pytest output")
@click.option("--coverage", is_flag=True, help="Measure code coverage (requires pytest-cov)")
def test(test_path, verbose, coverage):
    """Run the test suite with pytest."""
    click.secho("🧪 Running tests…\n", fg="cyan")

    cmd = ["pytest"]
    cmd.append(test_path or "tests/")
    cmd.append("--tb=short")

    if verbose:
        cmd.append("-v")
    if coverage:
        cmd.extend(["--cov=src", "--cov-report=term-missing", "--cov-report=html:htmlcov"])
        click.secho("📊 Coverage report will be written to htmlcov/", fg="yellow")

    try:
        result = subprocess.run(cmd)
        if result.returncode == 0:
            click.secho("\n✅ All tests passed!", fg="green", bold=True)
        else:
            click.secho(f"\n❌ Tests failed (exit code {result.returncode})", fg="red", bold=True)
        sys.exit(result.returncode)
    except KeyboardInterrupt:
        click.secho("\n⏹️  Tests interrupted", fg="yellow")
    except FileNotFoundError:
        click.secho("❌ pytest not found. Install with: pip install pytest", fg="red")


# ── benchmark ────────────────────────────────────────────────────────────────


@cli.command()
@click.option(
    "--duration",
    type=int,
    default=10,
    show_default=True,
    help="Target benchmark duration (informational)",
)
def benchmark(duration):
    """Run CPU and memory performance benchmarks."""
    import numpy as np

    click.secho(f"⚡ Running benchmarks (~{duration}s)…\n", fg="cyan", bold=True)
    results = []

    # CPU
    click.echo("1️⃣  CPU — matrix multiplications…", nl=False)
    t0 = time.perf_counter()
    iters = max(1, duration * 50)
    for _ in range(iters):
        np.dot(np.random.randn(100, 100), np.random.randn(100, 100))
    cpu_time = time.perf_counter() - t0
    click.secho(f"  done ({cpu_time:.3f}s)", fg="green")
    results.append(
        ["CPU matmul ×{:,}".format(iters), f"{cpu_time:.3f}s", f"{iters / cpu_time:.0f} ops/s"]
    )

    # Memory
    click.echo("2️⃣  Memory — large array operations…", nl=False)
    t1 = time.perf_counter()
    arr = np.random.randn(5_000, 500)
    _ = np.dot(arr, arr.T)
    mem_time = time.perf_counter() - t1
    click.secho(f"  done ({mem_time:.3f}s)", fg="green")
    results.append(["Memory (5k×500 matmul)", f"{mem_time:.3f}s", "—"])
    del arr

    click.secho("\n📊 Benchmark Results:", bold=True)
    click.echo(
        tabulate(results, headers=["Test", "Time", "Throughput"], tablefmt="rounded_outline")
    )


# ── setup ────────────────────────────────────────────────────────────────────


@cli.command()
def setup():
    """Bootstrap the lab environment (create dirs, validate config)."""
    click.secho("🔧 Setting up Aimran Data Science Lab…\n", fg="cyan", bold=True)

    steps = [
        ("data/raw", lambda: Path("data/raw").mkdir(parents=True, exist_ok=True)),
        ("data/processed", lambda: Path("data/processed").mkdir(parents=True, exist_ok=True)),
        ("models", lambda: Path("models").mkdir(parents=True, exist_ok=True)),
        ("logs", lambda: Path("logs").mkdir(parents=True, exist_ok=True)),
        ("notebooks", lambda: Path("notebooks").mkdir(parents=True, exist_ok=True)),
    ]

    for label, fn in steps:
        click.echo(f"  📁 Creating {label}…", nl=False)
        try:
            fn()
            click.secho("  ✅", fg="green")
        except Exception as exc:
            click.secho(f"  ❌  {exc}", fg="red")

    click.echo("\n  🔍 Checking key dependencies…")
    pkgs = ["streamlit", "fastapi", "pandas", "sklearn", "plotly", "psutil", "click"]
    missing = []
    for pkg in pkgs:
        try:
            __import__(pkg)
            click.secho(f"    ✅ {pkg}", fg="green")
        except ImportError:
            click.secho(f"    ❌ {pkg}  (not installed)", fg="red")
            missing.append(pkg)

    if missing:
        click.secho(
            f"\n⚠️  Missing packages: {', '.join(missing)}\n"
            "Run: pip install -r requirements.txt",
            fg="yellow",
        )
    else:
        click.secho("\n✅ Setup complete! All dependencies present.", fg="green", bold=True)


# ── logs ─────────────────────────────────────────────────────────────────────


@cli.command()
@click.option(
    "--tail", type=int, default=20, show_default=True, help="Number of last lines to show"
)
@click.option("--follow", "-f", is_flag=True, help="Follow log file in real time")
def logs(tail, follow):
    """View application logs."""
    log_file = Path("logs/app.log")

    if not log_file.exists():
        click.secho("❌ No log file found at logs/app.log", fg="red")
        sys.exit(1)

    click.secho(f"📜 Log file: {log_file}\n", fg="cyan")

    with open(log_file, "r", encoding="utf-8", errors="replace") as f:
        lines = f.readlines()

    for line in lines[-tail:]:
        _coloured_log_line(line.rstrip())

    if not follow:
        return

    # Follow mode
    click.secho("\n👁️  Following (Ctrl+C to stop)…\n", fg="yellow")
    try:
        with open(log_file, "r", encoding="utf-8", errors="replace") as f:
            f.seek(0, 2)  # seek to end
            while True:
                line = f.readline()
                if line:
                    _coloured_log_line(line.rstrip())
                else:
                    time.sleep(0.25)
    except KeyboardInterrupt:
        click.secho("\n⏹️  Stopped following logs.", fg="yellow")


def _coloured_log_line(line: str):
    lo = line.lower()
    if "error" in lo or "critical" in lo:
        click.secho(line, fg="red")
    elif "warning" in lo or "warn" in lo:
        click.secho(line, fg="yellow")
    elif "info" in lo:
        click.secho(line, fg="white")
    else:
        click.echo(line)


# ── automl ───────────────────────────────────────────────────────────────────


@cli.command()
@click.option("--file", "filepath", required=True, help="Path to training CSV")
@click.option("--target", required=True, help="Target column name")
@click.option(
    "--task",
    type=click.Choice(["classification", "regression"]),
    default="classification",
    show_default=True,
)
@click.option("--budget", type=int, default=60, show_default=True, help="Time budget (seconds)")
@click.option("--trials", type=int, default=20, show_default=True, help="Max trials")
def automl(filepath, target, task, budget, trials):
    """Run AutoML via the REST API and show the leaderboard."""
    import pandas as pd

    path = Path(filepath)
    if not path.exists():
        click.secho(f"❌ File not found: {filepath}", fg="red")
        sys.exit(1)

    click.secho(f"\n🤖 AutoML — {task} on column '{target}'", fg="cyan", bold=True)
    click.echo(f"   File: {filepath}")
    click.echo(f"   Budget: {budget}s  |  Trials: {trials}\n")

    try:
        df = pd.read_csv(path)
    except Exception as exc:
        click.secho(f"❌ Failed to load CSV: {exc}", fg="red")
        sys.exit(1)

    if target not in df.columns:
        click.secho(
            f"❌ Target column '{target}' not found in CSV. "
            f"Available columns: {', '.join(map(str, df.columns))}",
            fg="red",
        )
        sys.exit(1)

    payload = {
        "data": df.to_dict(orient="list"),
        "target": target,
        "task": task,
        "time_budget": budget,
        "n_trials": trials,
    }

    click.echo("📤 Sending request to API…")

    request = {"response": None, "error": None, "done": threading.Event()}

    def _call():
        try:
            request["response"] = _api_post("/automl/train", payload, timeout=budget + 30)
        except Exception as exc:
            request["error"] = str(exc)
        finally:
            request["done"].set()

    t = threading.Thread(target=_call, daemon=True)
    t.start()

    with click.progressbar(length=budget, label="AutoML running") as bar:
        elapsed = 0
        while not request["done"].is_set() and elapsed < budget:
            time.sleep(1)
            bar.update(1)
            elapsed += 1
        if not request["done"].is_set():
            bar.update(budget - elapsed)
            click.echo("\n⏳ Request still in progress — waiting for the API to finish…")

    if not request["done"].wait(timeout=budget + 30):
        request["error"] = f"API request timed out after {budget + 30}s"
    t.join(timeout=1)

    if request["error"]:
        click.secho(f"❌ API error: {request['error']}", fg="red")
        _connection_error("automl")
        sys.exit(1)

    r = request["response"]
    if r.status_code != 200:
        click.secho(f"❌ API returned HTTP {r.status_code}: {r.text}", fg="red")
        sys.exit(1)

    try:
        data = r.json()
    except Exception as exc:
        click.secho(f"❌ API returned an invalid response: {exc}", fg="red")
        sys.exit(1)

    lb = data.get("leaderboard", [])
    if lb:
        click.secho("\n📊 Leaderboard:", bold=True)
        click.echo(tabulate(lb, headers="keys", tablefmt="rounded_outline"))
    else:
        click.secho("\nℹ️  No leaderboard entries in the response.", fg="yellow")

    best = data.get("best_model", {})
    if best:
        click.secho(
            f"\n🥇 Best Model: {best.get('name', '—')}  (score={best.get('score', '—')})",
            fg="green",
            bold=True,
        )
        click.echo(json.dumps(best.get("params", {}), indent=2))
    else:
        click.secho("\nℹ️  No best-model summary in the response.", fg="yellow")


# ── train ────────────────────────────────────────────────────────────────────


@cli.command()
@click.option("--file", "filepath", required=True, help="Path to training CSV")
@click.option(
    "--model",
    "model_type",
    required=True,
    type=click.Choice(
        ["random_forest", "gradient_boosting", "neural_network", "logistic_regression"]
    ),
    help="Model type",
)
@click.option("--model-id", default=None, help="Custom model ID (auto-generated if omitted)")
@click.option(
    "--task",
    type=click.Choice(["classification", "regression"]),
    default="classification",
    show_default=True,
)
def train(filepath, model_type, model_id, task):
    """Quickly train a model via the REST API."""
    from datetime import datetime

    import pandas as pd

    path = Path(filepath)
    if not path.exists():
        click.secho(f"❌ File not found: {filepath}", fg="red")
        sys.exit(1)

    if not model_id:
        model_id = f"{model_type}-{datetime.now():%Y%m%d%H%M%S}"

    click.secho(f"\n🏋️  Training {model_type} ({task})", fg="cyan", bold=True)
    click.echo(f"   Model ID : {model_id}")
    click.echo(f"   File     : {filepath}\n")

    try:
        df = pd.read_csv(path)
    except Exception as exc:
        click.secho(f"❌ {exc}", fg="red")
        sys.exit(1)

    payload = {
        "data": df.to_dict(orient="list"),
        "model_type": model_type,
        "model_id": model_id,
        "task": task,
    }

    try:
        with click.progressbar(length=10, label="Training") as bar:
            r = _api_post("/train", payload, timeout=120)
            bar.update(10)
    except Exception:
        _connection_error("train")
        sys.exit(1)

    if r.status_code == 200:
        data = r.json()
        click.secho(
            f"\n✅ Model trained!  ID: {data.get('model_id', model_id)}", fg="green", bold=True
        )
        metrics = data.get("metrics", {})
        if metrics:
            rows = [(k, v) for k, v in metrics.items()]
            click.echo(tabulate(rows, headers=["Metric", "Value"], tablefmt="rounded_outline"))
    else:
        click.secho(f"❌ API returned HTTP {r.status_code}: {r.text}", fg="red")
        sys.exit(1)


# ── predict ──────────────────────────────────────────────────────────────────


@cli.command()
@click.option("--model-id", required=True, help="Model ID to use for prediction")
@click.option(
    "--features", required=True, help='Comma-separated feature values, e.g. "1.0,2.5,0.3"'
)
def predict(model_id, features):
    """Run a quick prediction via the REST API."""
    click.secho(f"\n🔮 Predicting with model: {model_id}", fg="cyan", bold=True)

    try:
        values = [float(v.strip()) for v in features.split(",")]
    except ValueError:
        click.secho("❌ Features must be comma-separated numbers (e.g. 1.0,2.5,0.3)", fg="red")
        sys.exit(1)

    payload = {"model_id": model_id, "features": values}

    try:
        r = _api_post("/predict", payload, timeout=15)
    except Exception:
        _connection_error("predict")
        sys.exit(1)

    if r.status_code == 200:
        data = r.json()
        pred = data.get("prediction")
        prob = data.get("probability")
        click.secho(f"\n✅ Prediction : {pred}", fg="green", bold=True)
        if prob is not None:
            click.secho(f"   Probability: {prob:.4f}", fg="green")
    else:
        click.secho(f"❌ HTTP {r.status_code}: {r.text}", fg="red")
        sys.exit(1)


# ── drift ────────────────────────────────────────────────────────────────────


@cli.command()
@click.option("--reference", "ref_path", required=True, help="Path to reference CSV")
@click.option("--current", "cur_path", required=True, help="Path to current CSV")
def drift(ref_path, cur_path):
    """Detect data drift between a reference and current dataset."""
    import pandas as pd

    for p in [ref_path, cur_path]:
        if not Path(p).exists():
            click.secho(f"❌ File not found: {p}", fg="red")
            sys.exit(1)

    click.secho("\n📡 Drift Detection", fg="cyan", bold=True)
    click.echo(f"   Reference : {ref_path}")
    click.echo(f"   Current   : {cur_path}\n")

    ref_df = pd.read_csv(ref_path)
    cur_df = pd.read_csv(cur_path)

    payload = {
        "reference": ref_df.to_dict(orient="list"),
        "current": cur_df.to_dict(orient="list"),
    }

    click.echo("📤 Sending to drift detection API…")
    try:
        r = _api_post("/drift/detect", payload, timeout=60)
    except Exception:
        _connection_error("drift")
        sys.exit(1)

    if r.status_code != 200:
        click.secho(f"❌ HTTP {r.status_code}: {r.text}", fg="red")
        sys.exit(1)

    data = r.json()
    overall = data.get("drift_detected", False)

    if overall:
        click.secho("🚨 DRIFT DETECTED", fg="red", bold=True)
    else:
        click.secho("✅ No significant drift detected", fg="green", bold=True)

    features = data.get("features", {})
    if features:
        rows = []
        for feat, info in sorted(
            features.items(), key=lambda x: x[1].get("score", 0), reverse=True
        ):
            score = info.get("score", 0)
            drifted = info.get("drifted", score > 0.5)
            flag = "🔴 YES" if drifted else "🟢 NO"
            rows.append([feat, f"{score:.4f}", flag])
        click.echo(
            tabulate(
                rows, headers=["Feature", "Drift Score", "Drifted"], tablefmt="rounded_outline"
            )
        )


# ── admin create-user ────────────────────────────────────────────────────────


@cli.group()
def admin():
    """Admin utilities."""
    pass


@admin.command("create-user")
@click.option("--username", required=True, help="Username")
@click.option("--email", required=True, help="Email address")
@click.option(
    "--role",
    default="analyst",
    show_default=True,
    type=click.Choice(["admin", "analyst", "viewer"]),
    help="User role",
)
def create_user(username, email, role):
    """Create a new platform user and print the generated API key."""
    click.secho(f"\n👤 Creating user: {username} ({role})", fg="cyan", bold=True)

    payload = {"username": username, "email": email, "role": role}

    try:
        r = _api_post("/admin/users", payload, timeout=10)
    except Exception:
        _connection_error("admin create-user")
        sys.exit(1)

    if r.status_code in (200, 201):
        data = r.json()
        api_key = data.get("api_key", "—")
        click.secho("\n✅ User created successfully!", fg="green", bold=True)
        rows = [
            ["Username", data.get("username", username)],
            ["Email", data.get("email", email)],
            ["Role", data.get("role", role)],
            ["User ID", data.get("user_id", "—")],
        ]
        click.echo(tabulate(rows, tablefmt="rounded_outline"))
        click.secho(f"\n🔑 API Key: {api_key}", fg="yellow", bold=True)
        click.secho("   ⚠️  Save this key — it will NOT be shown again.", fg="yellow")
    else:
        click.secho(f"❌ HTTP {r.status_code}: {r.text}", fg="red")
        sys.exit(1)


# ════════════════════════════════════════════════════════════════════════════
#  v3.0 COMMANDS  (Pillar A + B)
# ════════════════════════════════════════════════════════════════════════════

# ── helpers (v3.0) ───────────────────────────────────────────────────────────────────

_PROFILE_COLOURS = {"solo": "cyan", "dev": "yellow", "production": "red"}
_MODE_COLOURS = {"solo": "cyan", "offline_online": "yellow", "production": "red"}


def _load_aimran_config():
    """Load AimranConfig, printing a friendly error if aimran.toml is missing."""
    try:
        from src.aimran_config import load_config

        return load_config()
    except Exception as exc:
        click.secho(f"\u274c Failed to load aimran.toml: {exc}", fg="red")
        click.secho("   Create it with: python cli.py config --init", fg="yellow")
        raise SystemExit(1)


def _print_lab_banner(cfg) -> None:
    """Print the canonical v3.1 startup banner."""
    mode_colour = _MODE_COLOURS.get(cfg.mode, "white")
    click.secho(
        f"\n  \U0001f52c Aimran Data Science Lab v{cfg.platform.version}", fg="cyan", bold=True
    )
    click.secho("  " + "─" * 43, fg="white")
    click.secho("  Mode:      ", nl=False)
    click.secho(f"{cfg.mode}", fg=mode_colour, bold=True)
    click.secho(f"  Profile:   {cfg.profile} (legacy alias)")
    click.secho(f"  Storage:   SQLite (WAL) \u2192 {cfg.storage.sqlite_path}")
    auth_state = "enabled" if cfg.security.require_auth else "disabled (solo mode)"
    click.secho(f"  Auth:      {auth_state}")
    click.secho("  " + "─" * 43, fg="white")
    click.echo()


# ── lab ────────────────────────────────────────────────────────────────────────


@cli.command()
@click.option(
    "--profile",
    type=click.Choice(["solo", "dev", "production"]),
    default=None,
    help="Override the profile from aimran.toml for this session.",
)
@click.option(
    "--mode",
    "platform_mode",
    type=click.Choice(["solo", "offline_online", "production"]),
    default=None,
    help="Override the canonical platform mode for this session.",
)
@click.option("--host", default=None, help="Override server.host from aimran.toml.")
@click.option("--port", default=None, type=int, help="Override server.port from aimran.toml.")
@click.option(
    "--no-reload", "no_reload", is_flag=True, help="Disable hot-reload regardless of profile."
)
def lab(profile, platform_mode, host, port, no_reload):
    """
    Boot the full Aimran Data Science Lab (v3.0 one-command start).

    Reads aimran.toml, initialises the SQLite database and repository layer,
    then launches the FastAPI gateway.  Works with zero external services in
    the default 'solo' profile.

    \b
    Examples:
        python cli.py lab                          # uses aimran.toml
        python cli.py lab --mode offline_online    # canonical mode override
        python cli.py lab --profile dev            # legacy override
        python cli.py lab --port 9000 --no-reload  # override server settings
    """
    cfg = _load_aimran_config()

    # Apply CLI overrides
    if platform_mode or profile:
        from src.modes import legacy_profile_for_mode, normalize_mode

        selected_mode = normalize_mode(platform_mode or profile).value
        cfg.platform.mode = selected_mode
        cfg.platform.profile = legacy_profile_for_mode(selected_mode)
        from src.aimran_config import _apply_profile_adjustments

        _apply_profile_adjustments(cfg)
    if host:
        cfg.server.host = host
    if port:
        cfg.server.port = port
    if no_reload:
        cfg.server.reload = False

    _print_lab_banner(cfg)

    # ── Step 1: initialise SQLite ──────────────────────────────────────────
    click.echo("  Initialising storage...", nl=False)
    try:
        from src.db.sqlite_schema import init_sqlite

        init_sqlite(cfg.storage.sqlite_path, wal=cfg.storage.sqlite_wal)
        click.secho("  \u2713 SQLite ready", fg="green")
    except Exception as exc:
        click.secho(f"  \u274c SQLite init failed: {exc}", fg="red")
        raise SystemExit(1)

    # A prior mode apply leaves a durable pending restart.  Lab startup is the
    # supervised boundary that commits it after core storage is available.
    if not (platform_mode or profile):
        try:
            from src.config_store import ConfigStore

            runtime_store = ConfigStore(cfg.storage.sqlite_path)
            runtime_state = runtime_store.get_state(cfg.mode)
            if runtime_state.pending_restart:
                runtime_store.activate_pending()
                click.secho(f"  ✓ Runtime plan activated ({cfg.mode})", fg="green")
        except Exception as exc:
            click.secho(f"  ⚠ Runtime plan remains pending: {exc}", fg="yellow")

    # ── Step 2: initialise repository layer ─────────────────────────────
    click.echo("  Loading repositories...", nl=False)
    try:
        from src.repositories.factory import create_repositories

        repos = create_repositories(cfg)
        model_count = repos.models.count()
        exp_count = repos.experiments.count()
        click.secho(
            f"  \u2713 Repositories ready  "
            f"({model_count} model{'s' if model_count != 1 else ''}, "
            f"{exp_count} experiment{'s' if exp_count != 1 else ''})",
            fg="green",
        )
    except Exception as exc:
        click.secho(f"  \u274c Repository init failed: {exc}", fg="red")
        raise SystemExit(1)

    # ── Step 3: report what's coming up ──────────────────────────────────
    click.secho(f"  \u2713 FastAPI gateway starting on :{cfg.server.port}", fg="green")
    click.secho(f"\n  \u2192 API:   http://{cfg.server.host}:{cfg.server.port}", fg="cyan")
    click.secho(f"  \u2192 Docs:  http://{cfg.server.host}:{cfg.server.port}/docs", fg="cyan")
    click.secho("  \u2192 Dashboard (separate terminal): python cli.py dashboard", fg="cyan")
    click.secho("\n  Press Ctrl+C to stop all services.\n", fg="white")

    # ── Step 4: launch uvicorn ─────────────────────────────────────────────
    cmd = [
        "uvicorn",
        "src.api.main:app",
        "--host",
        cfg.server.host,
        "--port",
        str(cfg.server.port),
        "--workers",
        str(cfg.server.workers),
        "--log-level",
        cfg.observability.log_level.lower(),
    ]
    if cfg.server.reload:
        cmd.append("--reload")

    try:
        subprocess.run(cmd)
    except KeyboardInterrupt:
        click.secho("\n  \u23f9\ufe0f  Lab stopped.", fg="yellow")
    except FileNotFoundError:
        click.secho("\u274c uvicorn not found. Install with: pip install uvicorn", fg="red")


# ── config ────────────────────────────────────────────────────────────────────


@cli.command("config")
@click.option(
    "--set-profile",
    "set_profile",
    type=click.Choice(["solo", "dev", "production"]),
    default=None,
    help="Request a persistent mode using the legacy profile alias.",
)
@click.option(
    "--set-mode",
    "set_mode",
    type=click.Choice(["solo", "offline_online", "production"]),
    default=None,
    help="Request a persistent canonical platform mode.",
)
@click.option(
    "--init",
    "do_init",
    is_flag=True,
    help="Print the default aimran.toml content (for bootstrapping).",
)
def config_cmd(set_profile, set_mode, do_init):
    """
    Show or modify aimran.toml configuration.

    \b
    Examples:
        python cli.py config                        # show current config
        python cli.py config --set-mode offline_online  # request a persistent mode
        python cli.py config --init                 # print starter aimran.toml
    """
    toml_path = Path("aimran.toml")

    if do_init:
        click.secho("\n\U0001f4cb Default aimran.toml content:", fg="cyan", bold=True)
        click.echo(
            "\n  (This file already exists at: aimran.toml)\n"
            if toml_path.exists()
            else "\n  Paste this into aimran.toml at your project root:\n"
        )
        if toml_path.exists():
            click.echo(toml_path.read_text(encoding="utf-8"))
        return

    if set_profile or set_mode:
        cfg = _load_aimran_config()
        from src.config_store import ConfigStore
        from src.modes import normalize_mode

        selected_mode = normalize_mode(set_mode or set_profile)
        transaction_id, state = ConfigStore(cfg.storage.sqlite_path).request_mode(
            selected_mode, requested_by="cli"
        )
        click.secho(
            f"✓ Desired mode set to '{selected_mode.value}' (transaction {transaction_id[:8]}...).",
            fg="green",
            bold=True,
        )
        click.secho(
            "  Apply with: python cli.py mode status  |  restart with: python cli.py lab",
            fg="yellow",
        )
        return

    # Default: show current config summary
    cfg = _load_aimran_config()
    profile_colour = _PROFILE_COLOURS.get(cfg.profile, "white")

    click.secho("\n\U0001f527 Aimran Platform Configuration", fg="cyan", bold=True)
    click.secho("─" * 44, fg="white")

    sections = [
        (
            "Platform",
            [
                ("Name", cfg.platform.name),
                ("Version", cfg.platform.version),
                ("Mode", cfg.mode),
                ("Profile", cfg.profile),
            ],
        ),
        (
            "Server",
            [
                ("Host", cfg.server.host),
                ("Port", str(cfg.server.port)),
                ("Workers", str(cfg.server.workers)),
                ("Reload", str(cfg.server.reload)),
            ],
        ),
        (
            "Storage",
            [
                ("Primary", cfg.storage.primary),
                ("SQLite path", cfg.storage.sqlite_path),
                ("SQLite WAL", str(cfg.storage.sqlite_wal)),
                ("Redis", "enabled" if cfg.storage.redis.enabled else "disabled"),
                ("PostgreSQL", "enabled" if cfg.storage.postgres.enabled else "disabled"),
                ("Cloud sync", "enabled" if cfg.storage.cloud_sync.enabled else "disabled"),
            ],
        ),
        (
            "Security",
            [
                ("Auth required", str(cfg.security.require_auth)),
            ],
        ),
        (
            "AI Agent",
            [
                ("Enabled", str(cfg.ai_agent.enabled)),
                ("Provider", cfg.ai_agent.default_provider),
                ("Model", cfg.ai_agent.default_model),
                ("MCP port", str(cfg.ai_agent.mcp_server_port)),
            ],
        ),
        (
            "Observability",
            [
                ("Metrics", cfg.observability.metrics_backend),
                ("Log format", cfg.observability.log_format),
                ("Log level", cfg.observability.log_level),
            ],
        ),
    ]

    for section_name, rows in sections:
        click.secho(f"\n  {section_name}", bold=True)
        for key, val in rows:
            colour = profile_colour if (section_name == "Platform" and key == "Profile") else None
            label = f"    {key:<16}"
            click.echo(label, nl=False)
            if colour:
                click.secho(val, fg=colour, bold=True)
            else:
                click.echo(val)

    click.echo()


# ── mode (v3.1 control plane) ────────────────────────────────────────────────


@cli.group("mode")
def mode_group():
    """Inspect and apply the three durable platform runtime modes."""
    pass


@mode_group.command("list")
def mode_list():
    """List the canonical platform modes and their default services."""
    from src.modes import list_mode_presets

    rows = []
    for preset in list_mode_presets():
        rows.append(
            [
                preset["id"],
                preset["display_name"],
                preset["network_policy"],
                ", ".join(preset["default_services"]),
            ]
        )
    click.secho("\n⚙ Platform Modes", fg="cyan", bold=True)
    click.echo(
        tabulate(
            rows, headers=["ID", "Display name", "Network", "Defaults"], tablefmt="rounded_outline"
        )
    )


@mode_group.command("plan")
@click.argument(
    "mode_id", required=False, type=click.Choice(["solo", "offline_online", "production"])
)
@click.option("--json", "as_json", is_flag=True, help="Print the plan as JSON.")
def mode_plan(mode_id, as_json):
    """Show the effective plan for the current or requested mode."""
    cfg = _load_aimran_config()
    from src.runtime.transactions import RuntimeTransactionService

    runtime_plan, preflight = RuntimeTransactionService(cfg).plan(mode_id or cfg.mode)
    plan = runtime_plan.as_dict()
    plan["preflight"] = preflight.as_dict()
    if as_json:
        click.echo(json.dumps(plan, indent=2))
        return

    click.secho(f"\n⚙ Runtime plan: {plan['display_name']}", fg="cyan", bold=True)
    rows = [
        ["Current mode", plan["current_mode"]],
        ["Desired mode", plan["desired_mode"]],
        ["Preflight", "ready" if preflight.can_activate else "blocked"],
        ["Active revision", plan["active_revision"]],
        ["Desired revision", plan["desired_revision"]],
        ["Pending restart", plan["pending_restart"]],
        ["Storage", json.dumps(plan["storage"])],
        ["Default services", ", ".join(plan["default_services"])],
        ["Optional services", ", ".join(plan["optional_services"])],
        ["Engines", ", ".join(item["id"] for item in plan["engines"]) or "—"],
    ]
    click.echo(tabulate(rows, tablefmt="rounded_outline"))
    if preflight.issues:
        click.secho("\nPreflight issues", fg="yellow", bold=True)
        click.echo(
            tabulate(
                [
                    [issue.code, issue.severity, issue.component, issue.message]
                    for issue in preflight.issues
                ],
                headers=["Code", "Severity", "Component", "Message"],
                tablefmt="rounded_outline",
            )
        )


@mode_group.command("apply")
@click.argument("mode_id", type=click.Choice(["solo", "offline_online", "production"]))
@click.option(
    "--activate", is_flag=True, help="Commit immediately after validation (supervised startup)."
)
def mode_apply(mode_id, activate):
    """Persist a desired mode as one restart-safe transaction."""
    cfg = _load_aimran_config()
    from src.runtime.transactions import RuntimeTransactionService

    service = RuntimeTransactionService(cfg)
    result = service.apply(mode_id, requested_by="cli")
    if not result.transaction_id:
        click.secho("✗ Mode activation blocked by preflight.", fg="red", bold=True)
        for issue in result.preflight.issues:
            click.echo(f"  [{issue.severity}] {issue.code}: {issue.message}")
        raise SystemExit(1)
    transaction_id = result.transaction_id
    state = result.state
    if activate and state.pending_restart:
        result = service.activate(transaction_id)
        state = result.state
    click.secho(f"✓ Mode transaction {transaction_id} recorded.", fg="green", bold=True)
    click.echo(f"  Desired: {state.desired_mode}")
    click.echo(f"  Status:  {state.status}")
    if result.rolled_back:
        click.secho("  Activation failed; last-known-good mode was restored.", fg="red")
        raise SystemExit(1)
    if state.pending_restart:
        click.secho("  Restart required: run `python cli.py lab` to activate it.", fg="yellow")
    else:
        click.secho("  Runtime plan is healthy and active.", fg="green")


@mode_group.command("status")
def mode_status():
    """Show durable mode state and recent transactions."""
    cfg = _load_aimran_config()
    from src.config_store import ConfigStore

    store = ConfigStore(cfg.storage.sqlite_path)
    state = store.get_state(cfg.mode)
    click.secho("\n⚙ Runtime state", fg="cyan", bold=True)
    click.echo(tabulate([[k, v] for k, v in state.as_dict().items()], tablefmt="rounded_outline"))
    transactions = store.latest_transactions(limit=5)
    if transactions:
        click.secho("\nRecent transactions", bold=True)
        click.echo(
            tabulate(
                [[t["id"][:8], t["operation"], t["status"], t["created_at"]] for t in transactions],
                headers=["ID", "Operation", "Status", "Created"],
                tablefmt="rounded_outline",
            )
        )


@mode_group.command("rollback")
def mode_rollback():
    """Restore the last-known-good runtime mode."""
    cfg = _load_aimran_config()
    from src.config_store import ConfigStore

    try:
        transaction_id, state = ConfigStore(cfg.storage.sqlite_path).rollback(requested_by="cli")
    except RuntimeError as exc:
        click.secho(f"✗ Rollback unavailable: {exc}", fg="red")
        raise SystemExit(1)
    click.secho(f"✓ Rolled back runtime plan ({transaction_id[:8]}...).", fg="green", bold=True)
    click.echo(f"  Active mode: {state.current_mode}")


# ── package (v3.1 managed package control plane) ──────────────────────────────


@cli.group("package")
def package_group():
    """Plan and manage exact, cached package artifacts."""
    pass


def _package_manager():
    from src.packages import PackageManager

    cfg = _load_aimran_config()
    return PackageManager(
        cfg.storage.sqlite_path,
        cache_path=cfg.packages.cache_path,
        lockfile_path=cfg.packages.lockfile,
    )


def _package_requirements(specs, owner):
    from src.packages import PackageRequirement

    requirements = []
    for value in specs:
        parts = value.split(":", 2)
        if len(parts) != 3 or not all(parts):
            raise click.BadParameter(
                f"'{value}' must use manager:name:version, e.g. python:numpy:2.2.0"
            )
        try:
            requirements.append(PackageRequirement(parts[0], parts[1], parts[2], owner=owner))
        except ValueError as exc:
            raise click.BadParameter(str(exc)) from exc
    return requirements


@package_group.command("list")
@click.option("--status", type=click.Choice(["cached", "installed"]), default=None)
def package_list(status):
    """List cached and installed package records."""
    records = _package_manager().list(status=status)
    if not records:
        click.secho("No managed package records.", fg="yellow")
        return
    rows = [
        [record.manager, record.name, record.version, record.status, ", ".join(record.owners)]
        for record in records
    ]
    click.echo(
        tabulate(
            rows,
            headers=["Manager", "Name", "Version", "State", "Owners"],
            tablefmt="rounded_outline",
        )
    )


@package_group.command("cache")
@click.argument(
    "manager", type=click.Choice(["python", "rust", "r", "system", "container", "model"])
)
@click.argument("name")
@click.argument("version")
@click.argument("artifact", type=click.Path(exists=True, dir_okay=False, path_type=Path))
@click.option("--owner", default="platform", show_default=True)
@click.option("--sha256", default="", help="Expected SHA-256 digest of the artifact.")
def package_cache(manager, name, version, artifact, owner, sha256):
    """Cache and hash-verify a local artifact without executing it."""
    requirement = _package_requirements([f"{manager}:{name}:{version}"], owner)[0]
    record = _package_manager().cache_artifact(
        requirement, artifact, expected_sha256=sha256 or None
    )
    click.secho(f"✓ Cached {record.manager}:{record.name}@{record.version}", fg="green", bold=True)
    click.echo(f"  SHA-256: {record.sha256}")


@package_group.command("plan")
@click.argument("specs", nargs=-1, required=True)
@click.option("--owner", default="platform", show_default=True)
@click.option("--json", "as_json", is_flag=True, help="Print the plan as JSON.")
def package_plan(specs, owner, as_json):
    """Dry-run exact specs such as python:numpy:2.2.0."""
    plan = _package_manager().plan(_package_requirements(specs, owner))
    if as_json:
        click.echo(json.dumps(plan.as_dict(), indent=2))
        return
    click.echo(
        tabulate(
            [
                ["Can apply", plan.can_apply],
                [
                    "Install",
                    ", ".join(f"{item.manager}:{item.name}@{item.version}" for item in plan.install)
                    or "—",
                ],
                [
                    "Retain",
                    ", ".join(f"{item.manager}:{item.name}@{item.version}" for item in plan.retain)
                    or "—",
                ],
                [
                    "Missing",
                    ", ".join(f"{item.manager}:{item.name}@{item.version}" for item in plan.missing)
                    or "—",
                ],
                ["Conflicts", "; ".join(plan.conflicts) or "—"],
            ],
            tablefmt="rounded_outline",
        )
    )


@package_group.command("apply")
@click.argument("specs", nargs=-1, required=True)
@click.option("--owner", default="platform", show_default=True)
def package_apply(specs, owner):
    """Apply a fully cached package plan for one owner."""
    transaction_id, records = _package_manager().apply(
        _package_requirements(specs, owner), requested_by="cli"
    )
    click.secho(f"✓ Package transaction {transaction_id[:8]}... committed.", fg="green", bold=True)
    for record in records:
        click.echo(f"  {record.manager}:{record.name}@{record.version} ({record.status})")


@package_group.command("release")
@click.argument(
    "manager", type=click.Choice(["python", "rust", "r", "system", "container", "model"])
)
@click.argument("name")
@click.argument("version")
@click.option("--owner", required=True, help="Owner to release; other owners remain intact.")
def package_release(manager, name, version, owner):
    """Release one owner while retaining shared cached artifacts."""
    record = _package_manager().release(manager, name, version, owner=owner)
    if record is None:
        raise click.ClickException("Package record not found")
    click.echo(
        f"✓ {record.manager}:{record.name}@{record.version} is "
        f"{record.status}; owners: {', '.join(record.owners) or 'none'}"
    )


@package_group.command("runtimes")
def package_runtimes():
    """Detect supported runtimes without installing anything."""
    runtimes = _package_manager().detect_runtimes()
    rows = [
        [
            item.manager,
            item.executable,
            "available" if item.available else "missing",
            item.version or item.detail,
        ]
        for item in runtimes
    ]
    click.echo(
        tabulate(
            rows,
            headers=["Runtime", "Executable", "State", "Version/detail"],
            tablefmt="rounded_outline",
        )
    )


# ── sync ──────────────────────────────────────────────────────────────────────


@cli.group()
def sync():
    """Offline-to-online sync operations (Pillar B)."""
    pass


@sync.command("status")
def sync_status():
    """
    Show the pending sync queue.

    Lists all local changes that haven't been pushed to the remote store yet.
    """
    cfg = _load_aimran_config()
    try:
        from src.db.sqlite_schema import get_connection

        conn = get_connection(cfg.storage.sqlite_path)
        rows = conn.execute(
            "SELECT entity_type, entity_id, operation, created_at "
            "FROM sync_queue WHERE synced_at IS NULL ORDER BY created_at DESC LIMIT 50"
        ).fetchall()
        conn.close()
    except Exception as exc:
        click.secho(f"\u274c Cannot read sync queue: {exc}", fg="red")
        raise SystemExit(1)

    if not rows:
        click.secho("\u2713 Sync queue is empty — nothing pending.", fg="green")
        return

    click.secho(f"\n\U0001f504 Pending sync entries ({len(rows)})", fg="cyan", bold=True)
    table_rows = [
        [r["entity_type"], r["entity_id"][:12] + "...", r["operation"], r["created_at"]]
        for r in rows
    ]
    click.echo(
        tabulate(
            table_rows, headers=["Type", "Entity ID", "Op", "Queued at"], tablefmt="rounded_outline"
        )
    )


@sync.command("push")
@click.option("--dry-run", is_flag=True, help="Show what would be pushed without sending.")
def sync_push(dry_run):
    """
    Push pending offline changes to the remote store.

    Only meaningful when storage.postgres.enabled=true or
    storage.cloud_sync.enabled=true in aimran.toml.
    """
    cfg = _load_aimran_config()

    from src.sync.engine import SyncEngine

    engine = SyncEngine(cfg)
    stat = engine.status()

    if stat["pending_count"] == 0:
        click.secho("  \u2713 Sync queue is empty \u2014 nothing to push.", fg="green")
        return

    if not stat["remote_configured"]:
        click.secho(
            "  \u26a0\ufe0f  No remote configured.\n"
            "     Set storage.postgres.enabled=true (and url) in aimran.toml to enable push.",
            fg="yellow",
        )
        click.secho(
            f"  \u2139\ufe0f  {stat['pending_count']} "
            f"entr{'y' if stat['pending_count'] == 1 else 'ies'} "
            "queued and will push automatically when remote is configured.",
            fg="cyan",
        )
        return

    if not stat["is_online"]:
        click.secho(
            f"  \u274c Device appears offline. "
            f"{stat['pending_count']} entr{'y' if stat['pending_count'] == 1 else 'ies'} queued.",
            fg="red",
        )
        return

    click.secho(
        f"  {'[DRY RUN] ' if dry_run else ''}"
        f"Pushing {stat['pending_count']} pending "
        f"entr{'y' if stat['pending_count'] == 1 else 'ies'}...",
        fg="cyan",
    )

    result = engine.push(dry_run=dry_run)
    colour = "green" if result.success else "yellow"
    click.secho(f"  \u2713 {result.summary()}", fg=colour, bold=True)

    if result.conflict_records:
        click.secho(f"\n  \u26a0\ufe0f  {result.conflicts} conflict(s) detected:", fg="yellow")
        for cr in result.conflict_records:
            click.secho(
                f"     {cr.entity_type}/{cr.entity_id[:12]}... (local "
                f"v{cr.local_version} vs remote v{cr.remote_version})",
                fg="yellow",
            )

    if result.error_messages:
        click.secho("\n  Errors:", fg="red")
        for msg in result.error_messages:
            click.secho(f"     {msg}", fg="red")


@sync.command("pull")
def sync_pull():
    """Pull remote changes into the local SQLite store."""
    cfg = _load_aimran_config()

    from src.sync.engine import SyncEngine

    engine = SyncEngine(cfg)
    stat = engine.status()

    if not stat["remote_configured"]:
        click.secho(
            "  \u26a0\ufe0f  No remote configured.\n"
            "     Set storage.postgres.enabled=true in aimran.toml to enable pull.",
            fg="yellow",
        )
        return

    if not stat["is_online"]:
        click.secho("  \u274c Device appears offline.", fg="red")
        return

    click.secho("  Pulling remote changes...", fg="cyan")
    result = engine.pull()
    colour = "green" if result.success else "yellow"
    click.secho(f"  \u2713 {result.summary()}", fg=colour, bold=True)


# ── marketplace ───────────────────────────────────────────────────────────────


@cli.group("marketplace")
def marketplace_group():
    """Search and configure federated marketplace sources."""
    pass


def _marketplace_service():
    from src.extensions.marketplace import MarketplaceService

    cfg = _load_aimran_config()
    return MarketplaceService(
        cfg.storage.sqlite_path,
        marketplace_url=cfg.extensions.marketplace_url,
    )


@marketplace_group.command("sources")
def marketplace_sources():
    """List available catalog sources and their enabled state."""
    sources = _marketplace_service().sources()
    rows = [
        [
            source.id,
            source.name,
            "enabled" if source.enabled else "disabled",
            source.kind,
            source.last_error or "",
        ]
        for source in sources
    ]
    click.echo(
        tabulate(
            rows,
            headers=["ID", "Source", "State", "Adapter", "Last error"],
            tablefmt="rounded_outline",
        )
    )


@marketplace_group.command("enable")
@click.argument("source_id")
def marketplace_enable(source_id):
    """Enable a catalog source for future searches."""
    source = _marketplace_service().set_source_enabled(source_id, True)
    click.secho(f"✓ Marketplace source enabled: {source.name}", fg="green")


@marketplace_group.command("disable")
@click.argument("source_id")
def marketplace_disable(source_id):
    """Disable a catalog source without removing its offline cache."""
    source = _marketplace_service().set_source_enabled(source_id, False)
    click.secho(f"✓ Marketplace source disabled: {source.name}; cache retained", fg="yellow")


@marketplace_group.command("search")
@click.argument("query", required=False, default="")
@click.option(
    "--source", "source_ids", multiple=True, help="Limit search to one or more source IDs."
)
@click.option("--refresh", is_flag=True, help="Refresh selected online sources before searching.")
@click.option("--limit", default=20, type=click.IntRange(1, 200), show_default=True)
def marketplace_search(query, source_ids, refresh, limit):
    """Search the federated catalog; without --refresh this is offline-only."""
    result = _marketplace_service().search(
        query, source_ids=source_ids, refresh=refresh, limit=limit
    )
    rows = [
        [
            item["name"],
            item["version"],
            item["source_id"],
            item["item_kind"],
            "installable" if item["installable"] else "metadata",
        ]
        for item in result["results"]
    ]
    if rows:
        click.echo(
            tabulate(
                rows,
                headers=["Name", "Version", "Source", "Type", "Use"],
                tablefmt="rounded_outline",
            )
        )
    else:
        click.secho(
            "No cached results. Use --refresh with a query to contact selected sources.",
            fg="yellow",
        )
    if result["errors"]:
        click.secho(
            "Source errors: "
            + "; ".join(f"{key}: {value}" for key, value in result["errors"].items()),
            fg="yellow",
        )


# ── plugin ──────────────────────────────────────────────────────────────────


@cli.group("extension")
def extension_group():
    """Managed v3.1 extension catalog and lifecycle control."""
    pass


def _extension_registry():
    cfg = _load_aimran_config()
    from src.extensions.registry import ExtensionRegistry

    return ExtensionRegistry(
        cfg.storage.sqlite_path,
        extensions_root=Path("extensions"),
        data_root=Path("data/extensions"),
        mode=cfg.mode,
    )


@extension_group.command("catalog")
def extension_catalog():
    """List validated local/offline extension catalog entries."""
    entries = _extension_registry().list_catalog()
    if not entries:
        click.secho("No validated extensions found in extensions/.", fg="yellow")
        return
    rows = [
        [
            entry.id,
            entry.manifest.version,
            entry.manifest.name,
            entry.source,
            entry.trust,
            ", ".join(entry.manifest.compatible_modes),
        ]
        for entry in entries
    ]
    click.echo(
        tabulate(
            rows,
            headers=["ID", "Version", "Name", "Source", "Trust", "Modes"],
            tablefmt="rounded_outline",
        )
    )


@extension_group.command("list")
def extension_list():
    """List installed extensions and durable desired/active state."""
    states = _extension_registry().list_installed()
    if not states:
        click.secho("No installed extensions.", fg="yellow")
        return
    rows = [
        [
            state.id,
            state.version,
            state.installed_state,
            "enabled" if state.desired_enabled else "disabled",
            state.active_state,
            state.trust,
        ]
        for state in states
    ]
    click.echo(
        tabulate(
            rows,
            headers=["ID", "Version", "Installed", "Desired", "Active", "Trust"],
            tablefmt="rounded_outline",
        )
    )


@extension_group.command("install")
@click.argument("source_path", type=click.Path(exists=True, path_type=Path))
def extension_install(source_path):
    """Install and validate an extension folder or offline archive."""
    try:
        result = _extension_registry().install(source_path)
    except Exception as exc:
        click.secho(f"✗ Extension install failed: {exc}", fg="red")
        raise SystemExit(1)
    click.secho(
        f"✓ Installed {result.extension.id} {result.extension.version}.", fg="green", bold=True
    )
    click.echo(f"  Trust:   {result.extension.trust}")
    click.echo(f"  Status:  {result.effective_status}")
    click.echo(f"  Apply:   python cli.py extension enable {result.extension.id}")


@extension_group.command("enable")
@click.argument("extension_id")
def extension_enable(extension_id):
    """Persist desired enablement without loading untrusted code immediately."""
    try:
        result = _extension_registry().enable(extension_id)
    except Exception as exc:
        click.secho(f"✗ Extension enable failed: {exc}", fg="red")
        raise SystemExit(1)
    click.secho(f"✓ {extension_id} enabled as desired state.", fg="green", bold=True)
    click.echo(f"  Status: {result.effective_status}")
    click.echo(f"  Restart required: {'yes' if result.restart_required else 'no'}")


@extension_group.command("disable")
@click.argument("extension_id")
def extension_disable(extension_id):
    """Persist desired disablement while retaining code, settings, and data."""
    try:
        result = _extension_registry().disable(extension_id)
    except Exception as exc:
        click.secho(f"✗ Extension disable failed: {exc}", fg="red")
        raise SystemExit(1)
    click.secho(f"✓ {extension_id} disabled as desired state.", fg="yellow", bold=True)
    click.echo(f"  Retained data: {result.extension.data_path}")


@extension_group.command("apply")
@click.argument("extension_id", required=False)
def extension_apply(extension_id):
    """Apply desired extension states and record healthy/degraded/error status."""
    results = _extension_registry().apply(extension_id)
    if not results:
        click.secho("No installed extension changes to apply.", fg="yellow")
        return
    rows = [
        [item.extension.id, item.effective_status, item.extension.error or ""] for item in results
    ]
    click.echo(tabulate(rows, headers=["ID", "Status", "Diagnostics"], tablefmt="rounded_outline"))
    if any(item.effective_status == "error" for item in results):
        raise SystemExit(1)


@extension_group.command("component")
@click.argument("action", type=click.Choice(["enable", "disable"]))
@click.argument("extension_id")
@click.argument("component_id")
def extension_component(action, extension_id, component_id):
    """Toggle one nested optional component of an installed extension."""
    try:
        state = _extension_registry().set_component(
            extension_id, component_id, selected=action == "enable"
        )
    except Exception as exc:
        click.secho(f"✗ Component change failed: {exc}", fg="red")
        raise SystemExit(1)
    click.secho(
        f"✓ Component {component_id} {action}d for {extension_id}; apply/restart is pending.",
        fg="green",
        bold=True,
    )
    click.echo(f"  Parent state: {state.active_state}")


@extension_group.command("uninstall")
@click.argument("extension_id")
def extension_uninstall(extension_id):
    """Uninstall disabled code while retaining extension data by default."""
    try:
        result = _extension_registry().uninstall(extension_id)
    except Exception as exc:
        click.secho(f"✗ Extension uninstall failed: {exc}", fg="red")
        raise SystemExit(1)
    click.secho(
        f"✓ {extension_id} uninstalled; data retained at {result.extension.data_path}.",
        fg="green",
        bold=True,
    )


PLUGIN_DIR = Path("plugins")


def _discover_plugins() -> list[dict]:
    """Scan plugins/ directory for *.plugin.toml manifests."""
    plugins: list[dict] = []
    if not PLUGIN_DIR.exists():
        return plugins

    try:
        import tomllib as _tl
    except ImportError:
        try:
            import tomli as _tl  # type: ignore[no-redef]
        except ImportError:
            _tl = None  # type: ignore[assignment]

    for toml_file in sorted(PLUGIN_DIR.rglob("*.plugin.toml")):
        if _tl is None:
            plugins.append({"id": toml_file.stem, "name": toml_file.stem, "_path": str(toml_file)})
            continue
        try:
            with open(toml_file, "rb") as f:
                data = _tl.load(f)
            info = data.get("plugin", {})
            info["_path"] = str(toml_file)
            info["_enabled"] = Path(str(toml_file).replace(".plugin.toml", ".enabled")).exists()
            plugins.append(info)
        except Exception:
            plugins.append({"id": toml_file.stem, "name": toml_file.stem, "_path": str(toml_file)})

    return plugins


@cli.group()
def plugin():
    """Plugin management (Pillar A — optional feature extensions)."""
    pass


@plugin.command("list")
def plugin_list():
    """List all available plugins and their enabled/disabled state."""
    plugins = _discover_plugins()

    if not plugins:
        click.secho(
            "\u26a0\ufe0f  No plugins found.  Create plugins/ "
            "directory with *.plugin.toml manifests.",
            fg="yellow",
        )
        return

    rows = []
    for p in plugins:
        enabled = p.get("_enabled", False)
        icon = "\u2705" if enabled else "\u25ab\ufe0f "
        rows.append(
            [
                icon,
                p.get("id", p.get("name", "?")),
                p.get("name", ""),
                p.get("version", ""),
                p.get("category", ""),
                p.get("description", "")[:55],
            ]
        )

    click.secho("\n\U0001f9e9 Available Plugins", fg="cyan", bold=True)
    click.echo(
        tabulate(
            rows,
            headers=["  ", "ID", "Name", "Ver", "Category", "Description"],
            tablefmt="rounded_outline",
        )
    )


@plugin.command("enable")
@click.argument("plugin_id")
def plugin_enable(plugin_id):
    """Enable a plugin by its ID."""
    plugins = _discover_plugins()
    match = next((p for p in plugins if p.get("id") == plugin_id), None)
    if match is None:
        click.secho(
            f"\u274c Plugin '{plugin_id}' not found. Run `python cli.py plugin list`.", fg="red"
        )
        raise SystemExit(1)
    marker = Path(match["_path"].replace(".plugin.toml", ".enabled"))
    marker.touch()
    click.secho(f"\u2705 Plugin '{plugin_id}' enabled.", fg="green", bold=True)
    click.secho("   Restart the lab for changes to take effect: python cli.py lab", fg="yellow")


@plugin.command("disable")
@click.argument("plugin_id")
def plugin_disable(plugin_id):
    """Disable a plugin by its ID."""
    plugins = _discover_plugins()
    match = next((p for p in plugins if p.get("id") == plugin_id), None)
    if match is None:
        click.secho(f"\u274c Plugin '{plugin_id}' not found.", fg="red")
        raise SystemExit(1)
    marker = Path(match["_path"].replace(".plugin.toml", ".enabled"))
    if marker.exists():
        marker.unlink()
        click.secho(f"\u25ab\ufe0f  Plugin '{plugin_id}' disabled.", fg="yellow", bold=True)
    else:
        click.secho(f"\u2139\ufe0f  Plugin '{plugin_id}' was already disabled.", fg="cyan")


@plugin.command("info")
@click.argument("plugin_id")
def plugin_info(plugin_id):
    """Show detailed information about a plugin."""
    plugins = _discover_plugins()
    match = next((p for p in plugins if p.get("id") == plugin_id), None)
    if match is None:
        click.secho(f"\u274c Plugin '{plugin_id}' not found.", fg="red")
        raise SystemExit(1)

    enabled = match.get("_enabled", False)
    click.secho(f"\n\U0001f9e9 Plugin: {match.get('name', plugin_id)}", fg="cyan", bold=True)
    rows = [
        ["ID", match.get("id", "")],
        ["Version", match.get("version", "")],
        ["Category", match.get("category", "")],
        ["Description", match.get("description", "")],
        ["Manifest", match["_path"]],
        ["Status", "\u2705 enabled" if enabled else "\u25ab\ufe0f  disabled"],
    ]
    click.echo(tabulate(rows, tablefmt="rounded_outline"))
    if match.get("requirements"):
        req = match["requirements"]
        click.secho("\n  Requirements:", bold=True)
        if req.get("runtime"):
            click.echo(f"    runtime: {req['runtime']} >= {req.get('min_version', 'any')}")


if __name__ == "__main__":
    cli()
