using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

namespace AimranDataScienceLab.Engine;

/// <summary>
/// Manages external engine processes (Python, Rust, R) for local desktop deployments.
/// Handles process lifecycle (start/stop), health checks, port management, and log streaming.
/// </summary>
public interface IEngineManager
{
    /// <summary>Get status of all engines</summary>
    Task<EngineStatusSnapshot> GetStatusAsync();

    /// <summary>Start a specific engine</summary>
    Task<bool> StartEngineAsync(ExternalEngine engine, CancellationToken cancellationToken = default);

    /// <summary>Stop a specific engine</summary>
    Task<bool> StopEngineAsync(ExternalEngine engine, CancellationToken cancellationToken = default);

    /// <summary>Restart an engine</summary>
    Task<bool> RestartEngineAsync(ExternalEngine engine, CancellationToken cancellationToken = default);

    /// <summary>Subscribe to engine status changes</summary>
    IAsyncEnumerable<EngineStatusChange> WatchEngineStatusAsync(CancellationToken cancellationToken = default);

    /// <summary>Overload for interface compatibility</summary>
    IAsyncEnumerable<EngineStatusChange> WatchEngineStatusAsync(System.Collections.Generic.IAsyncEnumerable<object>? filter, CancellationToken cancellationToken);

    /// <summary>Get recent log entries for an engine</summary>
    Task<IReadOnlyList<string>> GetEngineLogsAsync(ExternalEngine engine, int lineCount = 50);

    /// <summary>Stream logs in real-time</summary>
    IAsyncEnumerable<string> StreamLogsAsync(ExternalEngine engine, CancellationToken cancellationToken = default);

    /// <summary>Configure engine settings</summary>
    Task ConfigureEngineAsync(ExternalEngine engine, EngineConfiguration config);

    /// <summary>Check if engine is available (binary exists, dependencies installed)</summary>
    Task<bool> IsEngineAvailableAsync(ExternalEngine engine);

    /// <summary>Auto-start enabled engines on app startup</summary>
    Task AutoStartEnginesAsync(CancellationToken cancellationToken = default);

    /// <summary>Gracefully shutdown all running engines</summary>
    Task ShutdownAllAsync(CancellationToken cancellationToken = default);
}

/// <summary>External engine types</summary>
public enum ExternalEngine
{
    Python,  // FastAPI on port 8100
    Rust,    // Actix-Web on port 8200
    R        // Plumber on port 8300
}

/// <summary>Engine process status</summary>
public enum EngineStatus
{
    Unknown,
    Running,
    Stopped,
    Error,
    Starting,
    Stopping,
    Unavailable  // Binary not found or dependencies missing
}

/// <summary>Status of all engines at a point in time</summary>
public record EngineStatusSnapshot(
    EngineProcessStatus Python,
    EngineProcessStatus Rust,
    EngineProcessStatus R,
    DateTime Timestamp
);

/// <summary>Status of a single engine</summary>
public record EngineProcessStatus(
    ExternalEngine Engine,
    EngineStatus Status,
    int? ProcessId,
    int Port,
    DateTime? LastStateChange,
    string? ErrorMessage = null,
    EngineMetrics? Metrics = null
);

/// <summary>Engine metrics snapshot</summary>
public record EngineMetrics(
    int MemoryMB,
    double CpuPercent,
    int ThreadCount,
    TimeSpan Uptime
);

/// <summary>Status change event</summary>
public record EngineStatusChange(
    ExternalEngine Engine,
    EngineStatus OldStatus,
    EngineStatus NewStatus,
    DateTime Timestamp
);

/// <summary>Engine configuration</summary>
public record EngineConfiguration(
    int Port,
    string? WorkingDirectory = null,
    Dictionary<string, string>? EnvironmentVariables = null,
    bool AutoStart = false,
    int? HealthCheckIntervalMs = 5000,
    int? ProcessTimeoutMs = 30000
);

/// <summary>Implementation of IEngineManager</summary>
public class EngineManager : IEngineManager, IDisposable
{
    private readonly HttpClient _httpClient;
    private readonly Dictionary<ExternalEngine, EngineProcessStatus> _engineStatus;
    private readonly Dictionary<ExternalEngine, Process?> _runningProcesses;
    private readonly Dictionary<ExternalEngine, EngineConfiguration> _engineConfigs;
    private readonly Dictionary<ExternalEngine, List<string>> _engineLogs;
    private readonly Dictionary<ExternalEngine, EngineManifestEntry> _manifestEntries;
    private readonly EngineManifest _manifest;
    private readonly string _engineRoot;
    private readonly string? _dataDirectory;
    internal string EngineRoot => _engineRoot;
    private readonly object _statusLock = new();
    private bool _closed;
    private WindowsJob? _job;

    // Channel for status change events
    private System.Collections.Concurrent.ConcurrentQueue<EngineStatusChange> _statusChangeQueue;

    /// <summary>
    /// Create an engine manager driven by <paramref name="manifest"/> (defaults to the resolved
    /// engines.json — an external override if present, otherwise the embedded default) with
    /// executables and working directories rooted at <paramref name="engineRoot"/> (defaults to
    /// %APPDATA%\AIMRAN Lab\Engines). Each host passes its own root so both launch identically
    /// from one source of truth (design spec §4, W4). <paramref name="dataDirectory"/> is the one
    /// folder that engines may read tables from.
    /// </summary>
    public EngineManager(HttpClient httpClient, EngineManifest? manifest = null, string? engineRoot = null, string? dataDirectory = null)
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _httpClient.Timeout = TimeSpan.FromSeconds(5);

        _engineRoot = string.IsNullOrWhiteSpace(engineRoot) ? DefaultEngineRoot() : engineRoot!;
        _manifest = manifest ?? EngineManifest.Resolve(_engineRoot);
        _dataDirectory = dataDirectory;

        _engineStatus = new();
        _runningProcesses = new();
        _engineConfigs = new();
        _engineLogs = new();
        _manifestEntries = new();
        _statusChangeQueue = new();

        InitializeFromManifest();
        InitializeStatusMap();
    }

    private static string DefaultEngineRoot()
    {
        var managed = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Aimran Lab", "Runtimes", "engines");
        var existing = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "AIMRAN Lab", "Engines");
        if (File.Exists(Path.Combine(managed, ".isolated"))) return managed;
        // An operator's existing manifest always takes precedence.
        if (File.Exists(Path.Combine(existing, "engines.json"))) return existing;
        return File.Exists(Path.Combine(managed, "engines.json")) ? managed : existing;
    }


    private static string ManifestId(ExternalEngine engine) => engine switch
    {
        ExternalEngine.Python => "python",
        ExternalEngine.Rust => "rust",
        ExternalEngine.R => "r",
        _ => throw new ArgumentOutOfRangeException(nameof(engine), engine, "Unknown engine.")
    };

    private void InitializeFromManifest()
    {
        foreach (var engine in Enum.GetValues<ExternalEngine>())
        {
            var id = ManifestId(engine);
            if (!_manifest.TryGet(id, out var entry))
            {
                throw new EngineManifestException(
                    $"Engine manifest ({_manifest.Source}) is missing required engine '{id}'.");
            }

            _manifestEntries[engine] = entry;
            _engineConfigs[engine] = new EngineConfiguration(
                Port: entry.DefaultPort,
                AutoStart: false,
                HealthCheckIntervalMs: engine == ExternalEngine.R ? 10000 : 5000,
                ProcessTimeoutMs: entry.StartupTimeoutSeconds * 1000
            );
        }
    }

    private void InitializeStatusMap()
    {
        lock (_statusLock)
        {
            foreach (var engine in Enum.GetValues<ExternalEngine>())
            {
                _engineStatus[engine] = new EngineProcessStatus(
                    Engine: engine,
                    Status: EngineStatus.Unknown,
                    ProcessId: null,
                    Port: _engineConfigs[engine].Port,
                    LastStateChange: null
                );
                _runningProcesses[engine] = null;
                _engineLogs[engine] = new List<string>();
            }
        }
    }

    public async Task<EngineStatusSnapshot> GetStatusAsync()
    {
        lock (_statusLock)
        {
            return new EngineStatusSnapshot(
                Python: _engineStatus[ExternalEngine.Python],
                Rust: _engineStatus[ExternalEngine.Rust],
                R: _engineStatus[ExternalEngine.R],
                Timestamp: DateTime.UtcNow
            );
        }
    }

    private readonly Dictionary<ExternalEngine, SemaphoreSlim> _starts =
        Enum.GetValues<ExternalEngine>().ToDictionary(e=>e,_=>new SemaphoreSlim(1));
    public async Task<bool> StartEngineAsync(ExternalEngine engine, CancellationToken cancellationToken = default)
    {
        var gate=_starts[engine];
        if (!await gate.WaitAsync(0, cancellationToken)) return false;
        try
        {
            // The other host may already own the broker. Never stop an adopted service.
            if (await HealthCheckAsync(engine, cancellationToken))
            {
                UpdateStatus(engine, EngineStatus.Running, null);
                return true;
            }
            lock (_statusLock) if (_runningProcesses[engine] is { HasExited:false }) return false;
            cancellationToken.ThrowIfCancellationRequested();
            return await LaunchAsync(engine,cancellationToken);
        }
        finally {gate.Release();}
    }
    private async Task<bool> LaunchAsync(ExternalEngine engine,CancellationToken cancellationToken)
    {
        try
        {
            lock (_statusLock)
            {


                UpdateStatus(engine, EngineStatus.Starting, "Starting engine...");
            }

            var config = _engineConfigs[engine];
            var process = CreateEngineProcess(engine, config);

            if (process == null)
            {
                UpdateStatus(engine, EngineStatus.Unavailable, "Engine binary not found or dependencies missing.");
                return false;
            }

            process.OutputDataReceived += (_, e) => AppendLog(engine, e.Data);
            process.ErrorDataReceived += (_, e) =>
            {
                AppendLog(engine, e.Data);
                if (engine == ExternalEngine.R && process.StartInfo.Environment.ContainsKey("AIMRAN_PORTABLE") && e.Data != null)
                    try { File.AppendAllText(Path.Combine(_engineRoot, "..", "work", "r", "startup.log"), e.Data + Environment.NewLine); } catch (IOException) { }
            };

            lock (_statusLock)
            {
                if (_closed) return false;
                process.Start();
                _runningProcesses[engine] = process;
                if (OperatingSystem.IsWindows())
                    try { (_job ??= new WindowsJob()).Add(process); }
                    catch (Win32Exception error) { AppendLog(engine, $"This engine would stay if the lab crashed: {error.Message}"); }
                UpdateStatus(engine, EngineStatus.Starting, "Waiting for health check", process.Id);
            }
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();

            // Poll readiness instead of sleeping a fixed second: Python imports torch and can take
             // much longer, while Rust usually binds in well under a second. A fixed delay is both
             // too short and needlessly slow — and it cannot distinguish "slow" from "crashed".
             var entry = _manifestEntries[engine];
             var deadline = DateTime.UtcNow.AddMilliseconds(config.ProcessTimeoutMs ?? 30000);

            while (true)
            {
                if (process.HasExited)
                {
                    var lastLine = GetLastLogLine(engine);
                    var detail = string.IsNullOrEmpty(lastLine) ? "" : $" Last output: {lastLine}";
                    lock (_statusLock)
                    {
                        _runningProcesses[engine] = null;
                    }
                    UpdateStatus(engine, EngineStatus.Error,
                        $"{entry.DisplayName} exited with code {process.ExitCode} while starting on port {config.Port}.{detail}");
                    return false;
                }

                if (await HealthCheckAsync(engine, cancellationToken))
                {
                    UpdateStatus(engine, EngineStatus.Running, null, process.Id);
                    return true;
                }

                if (DateTime.UtcNow >= deadline)
                    break;

                await Task.Delay(ReadinessPollIntervalMs, cancellationToken);
            }

            // Timed out: stop the half-started process rather than leave it bound to the port.
            await StopEngineAsync(engine, cancellationToken);
            UpdateStatus(engine, EngineStatus.Error,
                $"{entry.DisplayName} did not answer http://localhost:{config.Port}{entry.HealthPath} within {entry.StartupTimeoutSeconds}s.");
            return false;
        }
        catch (Exception ex)
        {
            UpdateStatus(engine, EngineStatus.Error, $"Failed to start: {ex.Message}");
            return false;
        }
    }

    public async Task<bool> StopEngineAsync(ExternalEngine engine, CancellationToken cancellationToken = default)
    {
        try
        {
            lock (_statusLock)
            {
                if (_engineStatus[engine].Status == EngineStatus.Stopped ||
                    _engineStatus[engine].Status == EngineStatus.Unknown)
                    return true;

                UpdateStatus(engine, EngineStatus.Stopping, "Stopping engine...");
            }

            Process? process = null;
            lock (_statusLock)
            {
                process = _runningProcesses[engine];
            }

            if (process != null && !process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                await Task.Run(() => process.WaitForExit(5000), cancellationToken);
            }

            lock (_statusLock)
            {
                _runningProcesses[engine] = null;
                UpdateStatus(engine, EngineStatus.Stopped, "Engine stopped");
            }

            return true;
        }
        catch (Exception ex)
        {
            UpdateStatus(engine, EngineStatus.Error, $"Failed to stop: {ex.Message}");
            return false;
        }
    }

    public async Task<bool> RestartEngineAsync(ExternalEngine engine, CancellationToken cancellationToken = default)
    {
        await StopEngineAsync(engine, cancellationToken);
        await Task.Delay(500, cancellationToken);
        return await StartEngineAsync(engine, cancellationToken);
    }

    public async IAsyncEnumerable<EngineStatusChange> WatchEngineStatusAsync(
        System.Collections.Generic.IAsyncEnumerable<object>? filter = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            while (_statusChangeQueue.TryDequeue(out var change))
            {
                yield return change;
            }

            await Task.Delay(100, cancellationToken);
        }
    }

    // For direct parameter-less call
    public IAsyncEnumerable<EngineStatusChange> WatchEngineStatusAsync(CancellationToken cancellationToken = default)
        => WatchEngineStatusAsync(null, cancellationToken);

    public async Task<IReadOnlyList<string>> GetEngineLogsAsync(ExternalEngine engine, int lineCount = 50)
    {
        lock (_statusLock)
        {
            var logs = _engineLogs[engine];
            return logs.Skip(Math.Max(0, logs.Count - lineCount)).ToList().AsReadOnly();
        }
    }

    public async IAsyncEnumerable<string> StreamLogsAsync(ExternalEngine engine, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        int lastCount = 0;

        while (!cancellationToken.IsCancellationRequested)
        {
            lock (_statusLock)
            {
                var logs = _engineLogs[engine];
                for (int i = lastCount; i < logs.Count; i++)
                {
                    yield return logs[i];
                }
                lastCount = logs.Count;
            }

            await Task.Delay(100, cancellationToken);
        }
    }

    public async Task ConfigureEngineAsync(ExternalEngine engine, EngineConfiguration config)
    {
        ArgumentNullException.ThrowIfNull(config);

        lock (_statusLock)
        {
            _engineConfigs[engine] = config;
        }
    }

    public Task<bool> IsEngineAvailableAsync(ExternalEngine engine)
    {
        var entry = _manifestEntries[engine];
        var executable = ResolveExecutable(entry);

        if (executable is null)
            return Task.FromResult(false);

        // A bare command (e.g. Rscript) must be probed on PATH; a resolved file either exists or not.
        if (Path.IsPathRooted(executable))
            return Task.FromResult(File.Exists(executable));

        return Task.FromResult(engine switch
        {
            ExternalEngine.Python => HasPythonInPath(),
            ExternalEngine.R => HasRInPath(),
            _ => true
        });
    }

    public async Task AutoStartEnginesAsync(CancellationToken cancellationToken = default)
    {
        foreach (var engine in Enum.GetValues<ExternalEngine>())
        {
            if (await IsEngineAvailableAsync(engine) && _engineConfigs[engine].AutoStart)
            {
                await StartEngineAsync(engine, cancellationToken);
            }
        }
    }

    public async Task ShutdownAllAsync(CancellationToken cancellationToken = default)
    {
        foreach (var engine in Enum.GetValues<ExternalEngine>())
        {
            await StopEngineAsync(engine, cancellationToken);
        }
    }

    // ── Private Helpers ──

    /// <summary>How often to re-check an engine's health while it is starting.</summary>
    private const int ReadinessPollIntervalMs = 300;

    /// <summary>Cap on retained log lines per engine (bounded memory for long runtimes).</summary>
    private const int MaxLogLines = 1000;

    /// <summary>
    /// Build the process for an engine from its manifest entry. One method for all engines (P6):
    /// the executable, working directory, and arguments all come from <c>engines.json</c>, and the
    /// port is injected as <c>{port}</c>, so no engine's launch details are special-cased in code.
    /// </summary>
    internal Process? CreateEngineProcess(ExternalEngine engine, EngineConfiguration config)
    {
        var entry = _manifestEntries[engine];

        var workingDirectory = config.WorkingDirectory
            ?? (string.IsNullOrWhiteSpace(entry.WorkingDirectory)
                ? _engineRoot
                : Path.Combine(_engineRoot, entry.WorkingDirectory));

        var executable = ResolveExecutable(entry);
        if (executable is null)
            return null;

        var psi = new ProcessStartInfo
        {
            // ArgumentList (not a single Arguments string) quotes each token itself, so paths
            // containing spaces survive intact (P8).
            FileName = executable,
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };

        if (File.Exists(Path.Combine(_engineRoot, ".managed")))
        {
            // Managed runtimes never inherit another environment's import paths or credentials.
            var runtime = Path.GetDirectoryName(_engineRoot)!;
            var scratch = Directory.CreateDirectory(Path.Combine(runtime, "work", entry.Id)).FullName;
            var retained = new[] { "SystemRoot", "WINDIR", "SystemDrive", "COMSPEC", "PATHEXT",
                "ProgramFiles", "ProgramFiles(x86)", "ProgramData", "NUMBER_OF_PROCESSORS", "PROCESSOR_ARCHITECTURE" };
            psi.Environment.Clear();
            foreach (var key in retained)
                if (Environment.GetEnvironmentVariable(key) is string value) psi.Environment[key] = value;
            psi.Environment["PATH"] = Path.GetDirectoryName(executable) + Path.PathSeparator + Environment.SystemDirectory;
            foreach (var key in new[] { "TEMP", "TMP", "HOME", "USERPROFILE", "LOCALAPPDATA", "APPDATA" })
                psi.Environment[key] = scratch;
            psi.Environment["AIMRAN_MANAGED"] = "1";
            if (File.Exists(Path.Combine(_engineRoot, ".portable")))
            {
                psi.Environment["AIMRAN_PORTABLE"] = "1";
                psi.Environment["MPLBACKEND"] = "Agg";
                if (entry.Id == "r")
                {
                    psi.Environment["R_HOME"] = Path.Combine(runtime, "R");
                    // R needs a system temp path and the real Windows profile for DLL discovery.
                    foreach (var name in new[] { "TEMP", "TMP", "USERPROFILE", "APPDATA", "LOCALAPPDATA", "USERNAME", "USERDOMAIN" })
                        if (Environment.GetEnvironmentVariable(name) is string value)
                            psi.Environment[name] = value;
                    psi.Environment["TMPDIR"] = Path.GetTempPath();
                    psi.Environment["R_USER"] = scratch;
                    psi.Environment["R_LIBS_SITE"] = Path.Combine(runtime, "R", "library");
                    psi.Environment["PATH"] = Path.Combine(runtime, "R", "bin", "x64") + ";" + Environment.SystemDirectory + ";" + Environment.GetEnvironmentVariable("SystemRoot");
                    psi.Environment["R_ARCH"] = "/x64";
                    psi.Environment["LANGUAGE"] = "en";
                }
            }
            psi.Environment["PYTHONNOUSERSITE"] = "1";
            psi.Environment["PYTHONUTF8"] = "1";
            psi.Environment["PYTHONDONTWRITEBYTECODE"] = "1";
            psi.Environment["R_LIBS_USER"] = Path.Combine(runtime, "R", "library");
        }

        // Isolated workers can't open the person's files at all, so they aren't pointed at any.
        if (_dataDirectory is not null && !File.Exists(Path.Combine(_engineRoot, ".isolated")))
            psi.Environment["AIMRAN_DATA_DIR"] = _dataDirectory;

        foreach (var arg in entry.Args)
        {
            psi.ArgumentList.Add(arg.Replace("{port}", config.Port.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal));
        }

        // Both pathways are set: the CLI argument above takes precedence by contract, and the
        // environment variable is the fallback every engine already honours.
        psi.Environment["AIMRAN_ENGINE_PORT"] = config.Port.ToString(CultureInfo.InvariantCulture);

        if (config.EnvironmentVariables != null)
        {
            foreach (var (key, value) in config.EnvironmentVariables)
            {
                psi.Environment[key] = value;
            }
        }

        return new Process { StartInfo = psi };
    }

    /// <summary>
    /// Resolve a manifest executable to a launchable path. A bare name (no directory separator) is
    /// a PATH lookup; a relative path is resolved against the engine root.
    /// </summary>
    private string? ResolveExecutable(EngineManifestEntry entry)
    {
        var executable = entry.Executable;
        if (File.Exists(Path.Combine(_engineRoot, ".isolated")))
        {
            var expected = Path.Combine(Path.GetDirectoryName(_engineRoot)!, "tools", "worker", "LabBroker.exe");
            if (!string.Equals(executable, expected, StringComparison.OrdinalIgnoreCase) ||
                entry.Args.Length != 3 || entry.Args[0] != entry.Id ||
                !Guid.TryParseExact(entry.Args[1], "N", out _) || entry.Args[2] != "{port}")
                return null;
        }

        if (string.IsNullOrWhiteSpace(executable))
            return null;

        if (!executable.Contains(Path.DirectorySeparatorChar) && !executable.Contains(Path.AltDirectorySeparatorChar))
            return executable; // Bare command — resolved from PATH by the OS.

        var path = Path.GetFullPath(executable, _engineRoot);

        if (File.Exists(path))
            return path;

        if (File.Exists(Path.Combine(_engineRoot, ".managed"))) return null;

        // A packaged interpreter may be absent while the same runtime is on PATH; fall back for
        // Python only, and let every other engine fail loud rather than run something unexpected.
        if (string.Equals(entry.Id, "python", StringComparison.OrdinalIgnoreCase))
            return "python";

        return null;
    }

    private void AppendLog(ExternalEngine engine, string? line)
    {
        if (string.IsNullOrWhiteSpace(line))
            return;

        lock (_statusLock)
        {
            _engineLogs[engine].Add($"[{DateTime.Now:HH:mm:ss}] {line}");
            if (_engineLogs[engine].Count > MaxLogLines)
                _engineLogs[engine].RemoveAt(0);
        }
    }

    private string? GetLastLogLine(ExternalEngine engine)
    {
        lock (_statusLock)
        {
            var logs = _engineLogs[engine];
            return logs.Count == 0 ? null : logs[^1];
        }
    }

    private async Task<bool> HealthCheckAsync(ExternalEngine engine, CancellationToken cancellationToken = default)
    {
        var port = _engineConfigs[engine].Port;
        var healthPath = _manifestEntries[engine].HealthPath;
        var url = $"http://127.0.0.1:{port}{(healthPath.StartsWith('/') ? healthPath : "/" + healthPath)}";

        try
        {
            using var response = await _httpClient.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            if(!response.IsSuccessStatusCode)return false;
            using var result=System.Text.Json.JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
            var state=result.RootElement.GetProperty("status");
            if(state.ValueKind==System.Text.Json.JsonValueKind.Array)state=state[0];
            return state.GetString()=="healthy";
        }
        catch
        {
            return false;
        }
    }

    private void UpdateStatus(ExternalEngine engine, EngineStatus newStatus, string? errorMessage = null, int? processId = null)
    {
        var oldStatus = _engineStatus[engine].Status;
        var now = DateTime.UtcNow;

        _engineStatus[engine] = new EngineProcessStatus(
            Engine: engine,
            Status: newStatus,
            ProcessId: processId ?? _engineStatus[engine].ProcessId,
            Port: _engineConfigs[engine].Port,
            LastStateChange: now,
            ErrorMessage: errorMessage
        );

        if (oldStatus != newStatus)
        {
            _statusChangeQueue.Enqueue(new EngineStatusChange(engine, oldStatus, newStatus, now));
        }
    }

    private string GetEnginePath(ExternalEngine engine)
    {
        var entry = _manifestEntries[engine];
        var subdirectory = string.IsNullOrWhiteSpace(entry.WorkingDirectory) ? entry.Id : entry.WorkingDirectory;
        return Path.Combine(_engineRoot, subdirectory);
    }

    private bool HasPythonInPath()
    {
        try
        {
            using var process = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = "python",
                    Arguments = "--version",
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    CreateNoWindow = true
                }
            };
            process.Start();
            process.WaitForExit(1000);
            return process.ExitCode == 0;
        }
        catch { return false; }
    }

    private bool HasRInPath()
    {
        try
        {
            using var process = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = "Rscript",
                    Arguments = "--version",
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    CreateNoWindow = true
                }
            };
            process.Start();
            process.WaitForExit(1000);
            return process.ExitCode == 0;
        }
        catch { return false; }
    }

    /// <summary>Ends the engines before it returns, because the program may end right after it.</summary>
    public void Dispose()
    {
        lock (_statusLock)
        {
            if (_closed) return;
            _closed = true;
            foreach (var process in _runningProcesses.Values.OfType<Process>())
            {
                if (!process.HasExited)
                {
                    try { process.Kill(true); } catch { }
                }
                process.Dispose();
            }
            if (OperatingSystem.IsWindows()) _job?.Dispose();
        }
    }
}

// Polyfill for IAsyncEnumerable parameter issue
public static class EngineManagerExtensions
{
    public static IAsyncEnumerable<EngineStatusChange> WatchEngineStatusAsync(
        this IEngineManager manager,
        CancellationToken cancellationToken = default)
        => manager.WatchEngineStatusAsync(null, cancellationToken);
}
