using System.Diagnostics;
using System.IO.Compression;
using AIMRAN_Data_Science_Lab.Services;
using AIMRAN_Data_Science_Lab.Services.Local;
using AIMRAN_Data_Science_Lab.Services.Marketplace;

namespace AimranDataScienceLab.Shared.Tests;

/// <summary>Runs a real Python, as the offline Windows app does with the one it brings along.</summary>
public sealed class ScriptRunnerTests : IDisposable
{
    private static readonly string Python = FindPython();
    private readonly TempFolder _folder = new();
    private readonly ScriptRunner _runner;

    public ScriptRunnerTests()
    {
        Directory.CreateDirectory(_folder["work"]);
        _runner = Runner(".managed", ".portable");
    }

    private static string FindPython()
    {
        if (Environment.GetEnvironmentVariable("LAB_TEST_PYTHON") is { Length: > 0 } chosen) return chosen;
        foreach (var name in new[] { "python3", "python" })
            try
            {
                using var asked = Process.Start(new ProcessStartInfo(name, ["-c", "import sys; print(sys.executable)"]) { RedirectStandardOutput = true, RedirectStandardError = true })!;
                var path = asked.StandardOutput.ReadToEnd().Trim();
                if (File.Exists(path)) return path;
            }
            catch (System.ComponentModel.Win32Exception) { }
        throw new InvalidOperationException("These tests need Python 3.11 or newer on the PATH.");
    }

    /// <summary>A runner that is ready for use, for tests of what is built on it.</summary>
    internal static ScriptRunner Portable(string work)
    {
        var folder = new TempFolder();
        Write(folder, "engines", [".managed", ".portable"]);
        return new ScriptRunner(folder["engines"], work, folder["packages"]);
    }

    private static void Write(TempFolder folder, string engines, string[] markers)
    {
        foreach (var marker in markers) folder.Write(Path.Combine(engines, marker), "");
        folder.Write(Path.Combine(engines, "engines.json"), $$"""{"schemaVersion":1,"engines":[{{string.Join(",", new[] { "python", "rust", "r" }.Select((id, i) => $$"""
            {"id":"{{id}}","displayName":"{{id}}","executable":{{System.Text.Json.JsonSerializer.Serialize(id == "python" ? Python : "missing/program")}},"args":[],"defaultPort":{{45201 + i}},"healthPath":"/health","startupTimeoutSeconds":60,"workingDirectory":""}
            """))}}]}""");
    }

    private ScriptRunner Runner(params string[] markers)
    {
        var engines = Path.Combine("lab" + string.Concat(markers), "engines");
        Write(_folder, engines, markers);
        return new ScriptRunner(_folder[engines], _folder["work"], _folder["packages"]) { Index = new Uri(_folder["index"]).AbsoluteUri };
    }

    private Task<CodeExecutionResult> Run(string code, CancellationToken ct = default) => _runner.RunAsync("python", code, ct);

    [Fact]
    public async Task Only_the_app_that_brings_its_own_python_runs_scripts()
    {
        Assert.True(_runner.Has("python"));
        Assert.False(_runner.Has("r")); // The file isn't there.
        Assert.False(Runner(".managed").Has("python"));
        Assert.False(Runner(".managed", ".portable", ".isolated").Has("python"));
        using var none = new ScriptRunner(null, _folder["work"]);
        Assert.False(none.Has("python"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => none.RunAsync("python", "print(1)", default));
    }

    [Fact]
    public async Task Code_starts_in_the_labs_folder_and_its_output_comes_back()
    {
        _folder.Write("work/orders.csv", "day,orders\n1,184\n");
        var ran = await Run("import sys\nprint(open('orders.csv').read(), 'é')\nprint('careful', file=sys.stderr)");
        Assert.True(ran.IsSuccess, ran.Stderr);
        Assert.Contains("1,184", ran.Stdout);
        Assert.Contains("é", ran.Stdout);
        Assert.Contains("careful", ran.Stderr);
        Assert.False(ran.HasFigure);
        Assert.Equal(["orders.csv"], Directory.GetFileSystemEntries(_folder["work"]).Select(Path.GetFileName));
    }

    [Fact]
    public async Task An_error_names_the_persons_line_and_not_the_labs()
    {
        var ran = await Run("print('before')\n\n1 / 0");
        Assert.False(ran.IsSuccess);
        Assert.Contains("before", ran.Stdout);
        Assert.Contains("line 3", ran.Stderr);
        Assert.Contains("ZeroDivisionError", ran.Stderr);
        Assert.DoesNotContain("runpy", ran.Stderr);
        Assert.Contains("SyntaxError", (await Run("print(")).Stderr);
        Assert.Equal(3, (await Run("import sys; sys.exit(3)")).ExitCode);
    }

    [Fact]
    public async Task Questions_end_instead_of_waiting_for_ever() =>
        Assert.Contains("EOFError", (await Run("input('Name? ')")).Stderr);

    [Fact]
    public async Task The_labs_keys_and_other_pythons_stay_out()
    {
        string[] names = ["AIMRAN_TEST_SECRET", "OPENAI_API_KEY", "PYTHONPATH", "PIP_INDEX_URL"];
        var before = names.ToDictionary(name => name, Environment.GetEnvironmentVariable);
        foreach (var name in names) Environment.SetEnvironmentVariable(name, "planted");
        try
        {
            var ran = await Run("import os\nprint([k for k, v in os.environ.items() if v == 'planted'], 'PATH' in os.environ)");
            Assert.Equal("[] True", ran.Stdout.Trim());
        }
        finally { foreach (var (name, value) in before) Environment.SetEnvironmentVariable(name, value); }
    }

    /// <summary>matplotlib looks for the fonts there, and importing it fails without this setting.</summary>
    [Fact]
    public void Code_learns_where_windows_is()
    {
        if (!OperatingSystem.IsWindows()) Environment.SetEnvironmentVariable("WINDIR", @"C:\Windows");
        var windows = Environment.GetEnvironmentVariable("WINDIR")!;

        Assert.Equal(windows, ToolServers.PlainEnvironment().GetValueOrDefault("WINDIR"));
    }

    [Fact]
    public async Task Stopping_ends_the_code_and_what_it_started()
    {
        using var stop = new CancellationTokenSource();
        var pids = _folder["work/pids.txt"];
        var run = Run($"""
            import os, subprocess, sys, time
            child = subprocess.Popen([sys.executable, '-c', 'import time; time.sleep(60)'])
            open('part', 'w').write(f'{"{os.getpid()} {child.pid}"}')
            os.replace('part', 'pids.txt')
            time.sleep(60)
            """, stop.Token);
        for (var began = Stopwatch.StartNew(); !File.Exists(pids) && !run.IsCompleted && began.Elapsed.TotalSeconds < 20;) await Task.Delay(20);
        var running = File.ReadAllText(pids).Split(' ').Select(id => Process.GetProcessById(int.Parse(id))).ToArray();
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
        Assert.All(running, process => Assert.True(process.WaitForExit(5000)));
    }

    [Fact]
    public async Task Code_ends_when_the_lab_closes()
    {
        var run = Run("import time; time.sleep(60)");
        await Task.Delay(300);
        _runner.Dispose();
        Assert.Same(run, await Task.WhenAny(run, Task.Delay(5000)));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
    }

    [Fact]
    public async Task Endless_output_is_cut_and_says_so()
    {
        var ran = await Run("for i in range(60000): print('x' * 99)");
        Assert.True(ran.IsSuccess, ran.Stderr);
        Assert.InRange(ran.Stdout.Length, 900_000, 1_100_000);
        Assert.EndsWith("The rest was left out.]", ran.Stdout.TrimEnd());
    }

    /// <summary>A wheel is a ZIP with the code and a few notes about it.</summary>
    private void Publish(string name, string version, string code)
    {
        Directory.CreateDirectory(_folder[$"index/{name}"]);
        var info = $"{name}-{version}.dist-info";
        using (var wheel = ZipFile.Open(_folder[$"index/{name}/{name}-{version}-py3-none-any.whl"], ZipArchiveMode.Create))
            foreach (var (file, text) in new[] { ($"{name}.py", code), ($"{info}/METADATA", $"Metadata-Version: 2.1\nName: {name}\nVersion: {version}\n"),
                ($"{info}/WHEEL", "Wheel-Version: 1.0\nGenerator: test\nRoot-Is-Purelib: true\nTag: py3-none-any\n"), ($"{info}/RECORD", $"{name}.py,,\n{info}/METADATA,,\n{info}/WHEEL,,\n{info}/RECORD,,\n") })
                using (var writer = new StreamWriter(wheel.CreateEntry(file).Open())) writer.Write(text);
        _folder.Write($"index/{name}/index.html", string.Concat(Directory.GetFiles(_folder[$"index/{name}"], "*.whl").Select(f => $"<a href=\"{Path.GetFileName(f)}\">{Path.GetFileName(f)}</a>")));
    }

    [Fact]
    public async Task Packages_are_installed_used_updated_and_removed_without_touching_the_bundled_ones()
    {
        var home = Path.GetDirectoryName((await Run("import os; print(os.__file__)")).Stdout.Trim())!;
        if (File.Exists(Path.Combine(home, "EXTERNALLY-MANAGED"))) return; // Linux keeps pip away from its own Python.
        Publish("labgreeter", "1.0", "said = 'hello'");
        Publish("labgreeter", "2.0", "said = 'welcome'");
        var bundled = (await _runner.ListPackagesAsync(default)).ToList();
        Assert.All(bundled, p => Assert.True(p.BuiltIn));
        Assert.Contains(bundled, p => p.Name == "pip");

        var installed = await _runner.InstallAsync("labgreeter", "1.0", default);
        Assert.True(installed.Success, installed.Message);
        Assert.Contains("labgreeter-1.0", installed.Message);
        Assert.Equal("hello", (await Run("import labgreeter; print(labgreeter.said)")).Stdout.Trim());
        Assert.True((await _runner.InstallAsync("labgreeter", "2.0", default)).Success);
        Assert.Equal("welcome", (await Run("import labgreeter; print(labgreeter.said)")).Stdout.Trim());
        var added = Assert.Single(await _runner.ListPackagesAsync(default), p => !p.BuiltIn);
        Assert.Equal(("labgreeter", "2.0"), (added.Name, added.Version));

        var missing = await _runner.InstallAsync("labnothing", "1.0", default);
        Assert.False(missing.Success);
        Assert.Contains("No matching distribution", missing.Message);

        var kept = await _runner.UninstallAsync("pip", default);
        Assert.False(kept.Success);
        Assert.Contains("comes with the lab", kept.Message);
        Assert.True((await _runner.UninstallAsync("LabGreeter", default)).Success);
        Assert.Equal(bundled.Select(p => p.Name).Order(), (await _runner.ListPackagesAsync(default)).Select(p => p.Name).Order());
    }

    [Fact]
    public async Task Options_and_addresses_are_not_package_names()
    {
        foreach (var name in new[] { "--index-url=http://bad.example", "git+https://bad.example/x", "a b", "" })
        {
            Assert.False((await _runner.InstallAsync(name, null, default)).Success);
            Assert.False((await _runner.UninstallAsync(name, default)).Success);
        }
        Assert.False((await _runner.InstallAsync("seaborn", "1 --pre", default)).Success);
        Assert.False(Directory.Exists(_folder["packages"]));
    }

    public void Dispose()
    {
        _runner.Dispose();
        _folder.Dispose();
    }
}
