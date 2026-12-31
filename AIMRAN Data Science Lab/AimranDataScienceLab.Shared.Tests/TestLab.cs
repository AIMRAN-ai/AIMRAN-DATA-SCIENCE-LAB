using AIMRAN_Data_Science_Lab.Models;
using AIMRAN_Data_Science_Lab.Models.Auth;
using AIMRAN_Data_Science_Lab.Services;
using AIMRAN_Data_Science_Lab.Services.Agent;
using AIMRAN_Data_Science_Lab.Services.Auth;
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
        services.AddSingleton<ISecretStore>(_ => new LocalSecretStore(Folder["secrets"]));
        services.AddSingleton<IJwtTokenService>(_ => new JwtTokenService("only for tests, and long enough to sign with"));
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

    /// <summary>Opens a lab window with this person signed in. Needs FakeAuth. Dispose it to close the window.</summary>
    public IServiceScope OpenWindow(AimranUser user)
    {
        Get<SqliteConnectionFactory>().Execute("INSERT OR IGNORE INTO users(user_id, username, password_hash, role, created_at) VALUES ($0, $1, '', $2, $3)",
            user.UserId.ToString(), user.Username, user.Role, user.CreatedAt.ToString("O"));
        var window = _services.CreateScope();
        ((FakeAuth)window.ServiceProvider.GetRequiredService<IAuthService>()).SignIn(user);
        window.ServiceProvider.GetRequiredService<LabWindow>();
        return window;
    }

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
