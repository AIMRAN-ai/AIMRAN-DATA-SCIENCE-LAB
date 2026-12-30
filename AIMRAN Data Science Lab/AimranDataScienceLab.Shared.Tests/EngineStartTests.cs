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
}
