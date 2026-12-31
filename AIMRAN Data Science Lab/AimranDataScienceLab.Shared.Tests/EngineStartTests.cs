using System.Diagnostics;
using AimranDataScienceLab.Engine;

namespace AimranDataScienceLab.Shared.Tests;

public sealed class EngineStartTests : IDisposable
{
    private readonly TempFolder _folder = new();
    public void Dispose() => _folder.Dispose();

    private ProcessStartInfo Start(params string[] markers)
    {
        _folder.Write("engines/python/python.exe", "x");
        foreach (var marker in markers) _folder.Write($"engines/{marker}", "");
        using var manager = new EngineManager(new HttpClient(), engineRoot: _folder["engines"], dataDirectory: _folder["work"]);
        return manager.CreateEngineProcess(ExternalEngine.Python, new EngineConfiguration(8100))!.StartInfo;
    }

    [Fact]
    public void Engines_open_the_labs_folder() =>
        Assert.Equal(_folder["work"], Start().Environment["AIMRAN_DATA_DIR"]);

    [Fact]
    public void Portable_engines_open_the_labs_folder() =>
        Assert.Equal(_folder["work"], Start(".managed", ".portable").Environment["AIMRAN_DATA_DIR"]);

    /// <summary>Its engines run for a minute and never answer, so they are always still starting.</summary>
    private EngineManager Slow()
    {
        var (program, wait) = OperatingSystem.IsWindows() ? (@"C:\\Windows\\System32\\PING.EXE", """ "-n","60","127.0.0.1" """) : ("/bin/sleep", "\"60\"");
        _folder.Write("engines/engines.json", $$"""{"schemaVersion":1,"engines":[{{string.Join(",", new[] { "python", "rust", "r" }.Select((id, i) => $$"""
            {"id":"{{id}}","displayName":"{{id}}","executable":"{{program}}","args":[{{wait}}],"defaultPort":{{45101 + i}},"healthPath":"/health","startupTimeoutSeconds":60,"workingDirectory":""}
            """))}}]}""");
        return new EngineManager(new HttpClient(), engineRoot: _folder["engines"]);
    }

    [Fact]
    public async Task Engines_end_with_the_lab_even_while_they_start()
    {
        using var lab = Slow();
        ExternalEngine[] all = Enum.GetValues<ExternalEngine>();
        foreach (var engine in all) _ = lab.StartEngineAsync(engine);
        var began = Stopwatch.StartNew();
        int?[] ids;
        do { await Task.Delay(50); var now = await lab.GetStatusAsync(); ids = [now.Python.ProcessId, now.Rust.ProcessId, now.R.ProcessId]; }
        while (ids.Contains(null) && began.Elapsed.TotalSeconds < 20);
        var running = ids.Select(id => Process.GetProcessById(id!.Value)).ToArray();

        lab.Dispose();
        Assert.All(running, engine => Assert.True(engine.WaitForExit(5000)));
    }

    [Fact]
    public async Task Nothing_starts_once_the_lab_has_closed()
    {
        var lab = Slow();
        lab.Dispose();
        lab.Dispose();
        var start = lab.StartEngineAsync(ExternalEngine.Python);
        await Task.WhenAny(start, Task.Delay(1500));
        var id = (await lab.GetStatusAsync()).Python.ProcessId;
        if (id is not null) Process.GetProcessById(id.Value).Kill();
        Assert.Null(id);
        Assert.False(await start);
    }

    [Fact]
    public void Windows_ends_engines_when_the_lab_crashes()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var engine = Process.Start(new ProcessStartInfo("ping.exe", "-n 60 127.0.0.1") { UseShellExecute = false, CreateNoWindow = true })!;
        using (var job = new WindowsJob()) job.Add(engine); // Windows lets go of the job in the same way when the lab's process is gone.
        Assert.True(engine.WaitForExit(5000));
    }
}
