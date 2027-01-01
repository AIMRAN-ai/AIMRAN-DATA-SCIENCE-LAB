using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AIMRAN_Data_Science_Lab.Services.Marketplace;
using AimranDataScienceLab.Engine;

namespace AIMRAN_Data_Science_Lab.Services.Local;

/// <summary>
/// Runs code with the Python and R that come with the offline Windows app, each time in a process of its own.
/// The app's engines answer on open local ports, so they stay unable to run code or change packages. Only the lab itself starts this,
/// after the person said so. Added packages go into a folder of the person's own. The bundled ones, which the engines use, never change.
/// </summary>
internal sealed partial class ScriptRunner : IDisposable
{
    private const int MostOutput = 1_000_000;
    private static readonly TimeSpan MostTimeForPackages = TimeSpan.FromMinutes(30);

    private const string RunPython = """
        import runpy, sys, traceback, warnings
        script, picture = sys.argv[1:]
        sys.argv = [script]
        failed = 0
        warnings.filterwarnings('ignore', message='FigureCanvasAgg is non-interactive')
        try:
            runpy.run_path(script, run_name='__main__')
        except Exception as error:
            trace = error.__traceback__
            while trace and trace.tb_frame.f_code.co_filename != script: trace = trace.tb_next
            traceback.print_exception(type(error), error, trace)
            failed = 1
        plt = sys.modules.get('matplotlib.pyplot')
        if plt and plt.get_fignums(): plt.savefig(picture, bbox_inches='tight', dpi=100)
        sys.exit(failed)
        """;

    private const string RunR = """
        given <- commandArgs(TRUE)
        png(given[[2]], width = 800, height = 600)
        source(given[[1]], encoding = "UTF-8", print.eval = TRUE, local = new.env(parent = globalenv()))
        invisible(dev.off())
        """;

    private const string List = """
        import json, site, sys
        from importlib.metadata import distributions
        own = site.getusersitepackages()
        def names(path): return [[d.metadata['Name'], d.version] for d in distributions(path=path) if d.metadata['Name']]
        print(json.dumps([names([own]), names([p for p in sys.path if p != own])]))
        """;

    private readonly string? _engines;
    private readonly string _work, _packages;
    private readonly SemaphoreSlim _changing = new(1);
    private readonly CancellationTokenSource _closing = new();

    /// <param name="engines">The folder of the app's engines, or null when there is none.</param>
    /// <param name="work">The lab's folder. Code starts there, so it finds the lab's files by name.</param>
    public ScriptRunner(string? engines, string work, string? packages = null)
    {
        bool Marked(string marker) => File.Exists(Path.Combine(engines!, marker));
        // Only the ZIP is marked as portable. A managed or isolated installation keeps its own rules.
        if (engines is not null && Marked(".managed") && Marked(".portable") && !Marked(".isolated")) _engines = Path.GetFullPath(engines);
        _work = work;
        _packages = packages ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AIMRAN Lab", "Packages");
    }

    internal string Index { get; init; } = "https://pypi.org/simple";

    public bool Has(string language) => Program(language) is not null;

    private string? Program(string language)
    {
        if (_engines is null || !EngineManifest.Resolve(_engines).TryGet(language, out var entry)) return null;
        var program = Path.GetFullPath(entry.Executable, _engines);
        return File.Exists(program) ? program : null;
    }

    public async Task<CodeExecutionResult> RunAsync(string language, string code, CancellationToken ct)
    {
        var folder = Directory.CreateTempSubdirectory("aimran-run-").FullName;
        try
        {
            var python = language == "python";
            var (script, picture) = (Path.Combine(folder, python ? "script.py" : "script.R"), Path.Combine(folder, "picture.png"));
            await File.WriteAllTextAsync(script, code, ct);
            var start = python ? Python("-c", RunPython, script, picture) : R(folder, script, picture);
            start.WorkingDirectory = Directory.CreateDirectory(_work).FullName;
            var clock = Stopwatch.StartNew();
            var (exit, output, errors) = await StartAsync(start, ct);
            var figure = File.Exists(picture) ? Convert.ToBase64String(await File.ReadAllBytesAsync(picture, ct)) : null;
            return new()
            {
                Stdout = output, Stderr = errors, ExitCode = exit, ExecutionTimeSeconds = Math.Round(clock.Elapsed.TotalSeconds, 3),
                HasFigure = figure is { Length: > 0 }, FigureBase64 = figure
            };
        }
        finally
        {
            try { Directory.Delete(folder, recursive: true); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { } // Windows cleans its temporary files.
        }
    }

    public async Task<IReadOnlyList<PackageInfo>> ListPackagesAsync(CancellationToken ct)
    {
        var (exit, output, errors) = await StartAsync(Python("-c", List), ct);
        if (exit != 0) throw new InvalidOperationException("The packages couldn't be listed. " + errors.Trim());
        var found = JsonSerializer.Deserialize<string[][][]>(output)!;
        // An added package hides a bundled one with the same name.
        return [.. found.SelectMany((names, i) => names.Select(n => new PackageInfo { Name = n[0], Version = n[1], BuiltIn = i == 1 })).DistinctBy(p => Plain(p.Name))];
    }

    public async Task<PackageActionResult> InstallAsync(string name, string? version, CancellationToken ct)
    {
        if (!PythonPackageIndex.IsName(name)) return Answer(name, false, "Give only the package's name on PyPI, such as seaborn.");
        if (version is not null && !Version().IsMatch(version)) return Answer(name, false, "Give a version number, such as 1.4.2.");
        // Ready-made packages only: building one runs its setup code and needs a compiler.
        var (worked, output, errors) = await PipAsync(ct, "install", "--user", "--only-binary=:all:", "--no-compile", "--no-warn-script-location",
            "--index-url", Index, version is null ? name : $"{name}=={version}");
        if (worked) return Answer(name, true, Lines(output, "Successfully installed") is { Length: > 0 } said ? said : $"{name} was already installed.");
        return Answer(name, false, errors.Contains("No matching distribution") ? $"{errors} PyPI may have it only as source code, which this lab can't build." : errors);
    }

    public async Task<PackageActionResult> UninstallAsync(string name, CancellationToken ct)
    {
        if (!PythonPackageIndex.IsName(name)) return Answer(name, false, "Give only the package's name, such as seaborn.");
        var found = (await ListPackagesAsync(ct)).FirstOrDefault(p => Plain(p.Name) == Plain(name));
        if (found is null) return Answer(name, false, $"{name} isn't installed.");
        if (found.BuiltIn) return Answer(name, false, $"{found.Name} comes with the lab, which needs it. Only packages that you added can be removed.");
        var (worked, _, errors) = await PipAsync(ct, "uninstall", "--yes", found.Name);
        return Answer(found.Name, worked, worked ? $"{found.Name} {found.Version} is removed." : errors);
    }

    private static PackageActionResult Answer(string name, bool worked, string message) => new() { Success = worked, PackageName = name, Message = message };
    private static string Plain(string name) => Separators().Replace(name, "-").ToLowerInvariant();
    private static string Lines(string text, string start) => string.Join(" ", text.Split('\n').Select(l => l.Trim()).Where(l => l.StartsWith(start, StringComparison.Ordinal)));

    private async Task<(bool Worked, string Output, string Errors)> PipAsync(CancellationToken ct, params string[] arguments)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(MostTimeForPackages);
        await _changing.WaitAsync(limit.Token);
        try
        {
            var start = Python(["-m", "pip", "--no-input", "--disable-pip-version-check", .. arguments]);
            // Not the lab's folder, which AI can write to.
            start.WorkingDirectory = Directory.CreateDirectory(_packages).FullName;
            var (exit, output, errors) = await StartAsync(start, limit.Token);
            var said = Lines(errors, "ERROR:").Replace("ERROR: ", "");
            return (exit == 0, output, said.Length > 0 ? said : errors.Trim());
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && !_closing.IsCancellationRequested)
        {
            return (false, "", $"This took longer than {MostTimeForPackages.TotalMinutes:0} minutes, so it was stopped.");
        }
        finally { _changing.Release(); }
    }

    private ProcessStartInfo Python(params string[] arguments)
    {
        // -P: modules come from Python's own folders, not from where it starts.
        var start = Start("python", ["-P", "-u", .. arguments]);
        start.Environment["PYTHONUSERBASE"] = _packages;
        start.Environment["PYTHONUTF8"] = "1";
        // The bundled packages come uncompiled. Compiled copies make every later start faster, but the app's folder stays as it was.
        start.Environment["PYTHONPYCACHEPREFIX"] = Path.Combine(_packages, "cache");
        start.Environment["MPLBACKEND"] = "Agg";
        start.Environment["PIP_CONFIG_FILE"] = OperatingSystem.IsWindows() ? "nul" : "/dev/null";
        return start;
    }

    private ProcessStartInfo R(string folder, string script, string picture)
    {
        var run = Path.Combine(folder, "run.R");
        File.WriteAllText(run, RunR);
        var start = Start("r", ["--vanilla", "--slave", "-f", run, "--args", script, picture]);
        var home = Path.Combine(Path.GetDirectoryName(_engines)!, "R");
        start.Environment["R_HOME"] = home;
        start.Environment["R_LIBS_SITE"] = start.Environment["R_LIBS_USER"] = Path.Combine(home, "library");
        if (OperatingSystem.IsWindows()) start.Environment["R_ARCH"] = "/x64";
        start.Environment["LANGUAGE"] = "en";
        start.Environment["PATH"] = Path.Combine(home, "bin", "x64") + Path.PathSeparator + start.Environment["PATH"];
        return start;
    }

    private ProcessStartInfo Start(string language, IEnumerable<string> arguments)
    {
        var start = new ProcessStartInfo(Program(language) ?? throw new InvalidOperationException($"This lab has no {language} of its own to run code with."), arguments)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
        };
        // Like added tool servers, it isn't given the lab's keys and settings.
        start.Environment.Clear();
        foreach (var (name, value) in ToolServers.PlainEnvironment()) start.Environment[name] = value;
        return start;
    }

    private async Task<(int Exit, string Output, string Errors)> StartAsync(ProcessStartInfo start, CancellationToken ct)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct, _closing.Token);
        stop.Token.ThrowIfCancellationRequested();
        using var process = Process.Start(start)!;
        // Windows then ends it, and whatever it started, when it is done and also when the lab crashes.
        WindowsJob? job = null;
        if (OperatingSystem.IsWindows())
            try { (job = new WindowsJob()).Add(process); }
            catch (Win32Exception) { }
        var (output, errors) = (new Heard(process.StandardOutput), new Heard(process.StandardError));
        try
        {
            process.StandardInput.Close(); // Code that asks a question gets no answer, instead of waiting for one.
            await process.WaitForExitAsync(stop.Token);
        }
        finally
        {
            try { process.Kill(entireProcessTree: true); }
            catch (Exception error) when (error is InvalidOperationException or Win32Exception or AggregateException) { }
            if (OperatingSystem.IsWindows()) job?.Dispose();
        }
        // Something it left behind may hold on to its output.
        await Task.WhenAny(Task.WhenAll(output.Done, errors.Done), Task.Delay(TimeSpan.FromSeconds(3), CancellationToken.None));
        return (process.ExitCode, output.Text, errors.Text);
    }

    /// <summary>What a program wrote, up to a limit. The rest is read too, or the program would stop and wait.</summary>
    private sealed class Heard
    {
        private readonly StringBuilder _text = new();
        private bool _cut;
        public Heard(StreamReader from) => Done = ReadAsync(from);
        public Task Done { get; }
        public string Text { get { lock (_text) return _cut ? $"{_text}\n[This is only the first million characters. The rest was left out.]" : _text.ToString(); } }

        private async Task ReadAsync(StreamReader from)
        {
            var part = new char[8192];
            try
            {
                for (int read; (read = await from.ReadAsync(part)) > 0;)
                    lock (_text)
                    {
                        var room = Math.Min(read, MostOutput - _text.Length);
                        _text.Append(part, 0, room);
                        _cut |= room < read;
                    }
            }
            catch (Exception error) when (error is IOException or ObjectDisposedException or InvalidOperationException) { }
        }
    }

    public void Dispose()
    {
        try { _closing.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    [GeneratedRegex(@"\A[0-9][0-9A-Za-z.!+]{0,40}\z")]
    internal static partial Regex Version();

    [GeneratedRegex("[-_.]+")]
    private static partial Regex Separators();
}
