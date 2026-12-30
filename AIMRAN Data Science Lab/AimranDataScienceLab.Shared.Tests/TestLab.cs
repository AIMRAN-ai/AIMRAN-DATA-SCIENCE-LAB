using AIMRAN_Data_Science_Lab.Models;
using AIMRAN_Data_Science_Lab.Services;
using AimranDataScienceLab.Engine;
using AimranDataScienceLab.Engine.Data;
using AimranDataScienceLab.Gateway;
using Microsoft.Extensions.DependencyInjection;

namespace AimranDataScienceLab.Shared.Tests;

/// <summary>
/// The lab as the app builds it, with a temporary database and folder and a stand-in for the Python engine.
/// </summary>
public sealed class TestLab : IDisposable
{
    private readonly ServiceProvider _services;

    public TestLab(Action<IServiceCollection>? configure = null)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddAimranDataScienceLab();
        services.AddSingleton(_ =>
        {
            var db = new SqliteConnectionFactory(Folder["lab.db"]);
            DatabaseInitializer.Initialize(db);
            return db;
        });
        services.AddSingleton(_ => new LabWorkspace(Folder["work"]));
        services.AddSingleton(_ => Engine.Client());
        configure?.Invoke(services);
        _services = services.BuildServiceProvider();
    }

    public TempFolder Folder { get; } = new();
    public FakeEngine Engine { get; } = new();
    public IServiceProvider Services => _services;
    public LabWorkspace Workspace => Get<LabWorkspace>();
    public IDatasetService Datasets => Get<IDatasetService>();

    public T Get<T>() where T : notnull => _services.GetRequiredService<T>();

    /// <summary>Saves the text as a file in the lab's folder and records it as a dataset.</summary>
    public Task<Dataset> ImportAsync(string name, string csv) =>
        Datasets.CreateAsync(name, Folder.Write($"work/datasets/{name}.csv", csv));

    public void Dispose()
    {
        _services.Dispose();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        Folder.Dispose();
    }
}
