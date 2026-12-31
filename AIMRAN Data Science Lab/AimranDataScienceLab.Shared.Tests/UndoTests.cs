using System.Text.Json;
using AIMRAN_Data_Science_Lab.Models.Auth;
using AIMRAN_Data_Science_Lab.Services;
using AIMRAN_Data_Science_Lab.Services.Agent;
using AimranDataScienceLab.Engine.Data;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;

namespace AimranDataScienceLab.Shared.Tests;

public sealed class UndoTests : IDisposable
{
    private readonly TestLab _lab;
    private readonly IServiceScope _window;
    private readonly LabCaller _caller;
    private readonly AimranUser _ana = new() { Username = "ana", PasswordHash = "", Role = AimranRoles.DataScientist };
    private readonly string _note;
    private Func<UndoScope, Task> _change = _ => Task.CompletedTask;

    public UndoTests()
    {
        LabTool Tool(string name, ToolRisk risk) => new(name, name, "For tests.", [new("text", ToolType.Text, "Any text.")], AimranPermission.ViewDatasets, risk,
            (_, _) => Task.FromResult(new LabAction("Change something", async (context, _) =>
            {
                await _change(context.Undo);
                return new LabToolResult("done");
            })));
        _lab = new TestLab(services =>
        {
            services.AddScoped<IAuthService, FakeAuth>();
            services.AddSingleton(Tool("change", ToolRisk.Undoable));
            services.AddSingleton(Tool("ask", ToolRisk.Ask));
        });
        _window = _lab.OpenWindow(_ana);
        _caller = new LabCaller(_ana.UserId, "Codex", "codex-1");
        _note = _lab.Folder.Write("work/note.txt", "before");
    }

    private ActivityLog Log => _lab.Get<ActivityLog>();
    private UndoStore Undo => _lab.Get<UndoStore>();
    private ActivityEntry Last => Log.Recent(_ana.UserId, 1)[0];

    private async Task<LabToolResult> Change(Func<UndoScope, Task> change, string tool = "change", string text = "x")
    {
        _change = change;
        return await _lab.Get<LabToolRunner>().CallAsync(_caller, tool, JsonSerializer.SerializeToElement(new { text }), TimeSpan.FromSeconds(10), default);
    }

    private Task Write(UndoScope undo, string path, string text)
    {
        undo.BeforeChange(path);
        return File.WriteAllTextAsync(path, text);
    }

    [Fact]
    public async Task Open_pages_hear_of_a_half_done_change_and_of_its_undo()
    {
        var heard = 0;
        _lab.Get<LabChanges>().Happened += () => heard++;
        await Change(async undo =>
        {
            await Write(undo, _note, "after");
            throw new IOException("The disk is full.");
        });
        Assert.Equal(1, heard);
        await Undo.UndoAsync(_ana.UserId, Last.Id);
        Assert.Equal(2, heard);
    }

    [Fact]
    public async Task Undo_restores_an_overwritten_file()
    {
        await Change(undo => Write(undo, _note, "after"));
        Assert.True(Last.CanUndo);
        await Undo.UndoAsync(_ana.UserId, Last.Id);
        Assert.Equal("before", File.ReadAllText(_note));
        Assert.False(Last.CanUndo);
    }

    [Fact]
    public async Task Undo_removes_a_new_file()
    {
        var path = _lab.Folder["work/new/idea.txt"];
        await Change(undo =>
        {
            undo.BeforeChange(path);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            return File.WriteAllTextAsync(path, "hello");
        });
        await Undo.UndoAsync(_ana.UserId, Last.Id);
        Assert.False(File.Exists(path));
    }

    [Fact]
    public async Task Undo_restores_a_deleted_file()
    {
        await Change(undo =>
        {
            undo.BeforeChange(_note);
            File.Delete(_note);
            return Task.CompletedTask;
        });
        await Undo.UndoAsync(_ana.UserId, Last.Id);
        Assert.Equal("before", File.ReadAllText(_note));
    }

    [Fact]
    public async Task Undo_removes_a_created_dataset_and_its_copy()
    {
        var outside = _lab.Folder.Write("orders.csv", "a,b\n1,2\n");
        AIMRAN_Data_Science_Lab.Models.Dataset? made = null;
        await Change(async undo =>
        {
            made = await _lab.Datasets.CreateAsync("Orders", outside);
            undo.Added(made.FilePath);
            undo.Created("dataset", made.Id);
        });
        await Undo.UndoAsync(_ana.UserId, Last.Id);
        Assert.Null(await _lab.Datasets.GetByIdAsync(made!.Id));
        Assert.False(File.Exists(made.FilePath));
        Assert.True(File.Exists(outside));
    }

    [Fact]
    public async Task Undo_keeps_a_dataset_that_is_in_use()
    {
        AIMRAN_Data_Science_Lab.Models.Dataset? made = null;
        await Change(async undo =>
        {
            made = await _lab.ImportAsync("Orders", "a,b\n1,2\n");
            undo.Created("dataset", made.Id);
        });
        var project = await _lab.Get<IProjectService>().CreateAsync("Shop", "/tmp/shop");
        await _lab.Get<IExperimentService>().CreateAsync("Try", project.Id, made!.Id);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => Undo.UndoAsync(_ana.UserId, Last.Id));
        Assert.Contains("Orders", error.Message);
        Assert.NotNull(await _lab.Datasets.GetByIdAsync(made.Id));
        Assert.True(Last.CanUndo);
    }

    [Fact]
    public async Task Undo_refuses_when_the_file_changed_since()
    {
        await Change(undo => Write(undo, _note, "after"));
        File.WriteAllText(_note, "my own edit");
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => Undo.UndoAsync(_ana.UserId, Last.Id));
        Assert.Contains("note.txt", error.Message);
        Assert.Equal("my own edit", File.ReadAllText(_note));
    }

    [Fact]
    public async Task Undo_works_once_and_only_for_its_owner()
    {
        await Change(undo => Write(undo, _note, "after"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Undo.UndoAsync(Guid.NewGuid(), Last.Id));
        await Undo.UndoAsync(_ana.UserId, Last.Id);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Undo.UndoAsync(_ana.UserId, Last.Id));
        Assert.Equal("before", File.ReadAllText(_note));
    }

    [Fact]
    public async Task Change_is_refused_when_undo_cannot_be_stored()
    {
        File.WriteAllText(_lab.Folder["undo"], "a file where the undo folder should be");
        var result = await Change(undo => Write(undo, _note, "after"));
        Assert.True(result.IsError);
        Assert.Contains("undo", result.Text);
        Assert.Equal("before", File.ReadAllText(_note));
    }

    [Fact]
    public async Task A_change_that_fails_halfway_can_be_undone()
    {
        var result = await Change(async undo =>
        {
            await Write(undo, _note, "after");
            throw new InvalidOperationException("The disk is full.");
        });
        Assert.True(result.IsError);
        Assert.Equal("The disk is full.", Last.Message);
        await Undo.UndoAsync(_ana.UserId, Last.Id);
        Assert.Equal("before", File.ReadAllText(_note));
    }

    [Fact]
    public async Task A_call_that_changed_nothing_has_no_undo()
    {
        await Change(_ => Task.CompletedTask);
        Assert.False(Last.CanUndo);
        Assert.Equal(("Codex", "change", LabCallState.Done), (Last.Client, Last.Tool, Last.State));
    }

    [Fact]
    public async Task Long_arguments_are_shortened_in_the_log()
    {
        await Change(_ => Task.CompletedTask, text: new string('x', 100_000));
        Assert.InRange(Last.Arguments.Length, 100, 5_000);
    }

    [Fact]
    public async Task Nothing_runs_when_the_log_cannot_be_written()
    {
        _lab.Get<SqliteConnectionFactory>().Execute("DROP TABLE agent_activity");
        var ran = false;
        var result = await Change(_ => { ran = true; return Task.CompletedTask; });
        Assert.True(result.IsError);
        Assert.False(ran);
    }

    [Fact]
    public async Task Approved_and_refused_calls_are_recorded()
    {
        var call = Change(_ => Task.CompletedTask, "ask");
        Assert.Equal(LabCallState.Waiting, Last.State);
        _lab.Get<LabCalls>().Decide(_ana.UserId, Last.Id, approve: true);
        await call;
        Assert.Equal(LabCallState.Done, Last.State);
        var audit = await _window.ServiceProvider.GetRequiredService<IAuditService>().GetByUserAsync(_ana.UserId);
        Assert.Contains(audit, entry => entry.Detail!.Contains("Change something") && entry.Detail.Contains("Codex"));

        ((FakeAuth)_window.ServiceProvider.GetRequiredService<IAuthService>()).User = _ana with { Role = AimranRoles.Viewer };
        await Change(_ => Task.CompletedTask);
        Assert.Equal(LabCallState.Failed, Last.State);
        Assert.Contains("Viewer", Last.Message);
    }

    [Fact]
    public void Calls_left_open_by_a_crash_are_marked_interrupted()
    {
        _lab.Get<SqliteConnectionFactory>().Execute($"""
            INSERT INTO agent_activity(id, user_id, client, tool, title, summary, arguments, state, started_at)
            VALUES ('old', '{_ana.UserId}', 'Codex', 'change', 'Change', 'Change', '{"{}"}', 'Running', '2020-01-01T00:00:00Z')
            """);
        var log = new ActivityLog(_lab.Get<SqliteConnectionFactory>(), new TestClock { Now = new DateTimeOffset(2020, 1, 2, 0, 0, 0, TimeSpan.Zero) });
        Assert.Contains("closed", log.Recent(_ana.UserId, 1)[0].Message);
    }

    [Fact]
    public void Upgrade_from_version_5_keeps_data()
    {
        using var db = new SqliteConnectionFactory(_lab.Folder["old.db"]);
        DatabaseInitializer.Initialize(db);
        using var connection = db.CreateConnection();
        void Run(string sql) { using var command = connection.CreateCommand(); command.CommandText = sql; command.ExecuteNonQuery(); }
        Run("DROP TABLE agent_activity; DROP TABLE agent_undo; DROP TABLE agent_connections; DELETE FROM schema_version; INSERT INTO schema_version VALUES (5)");
        Run("INSERT INTO system_settings(key, value, updated_at) VALUES ('kept', 'yes', '')");
        DatabaseInitializer.Initialize(db);
        Run("SELECT * FROM agent_activity; SELECT * FROM agent_undo; SELECT * FROM agent_connections");
        using var read = connection.CreateCommand();
        read.CommandText = "SELECT value FROM system_settings WHERE key = 'kept'";
        Assert.Equal("yes", read.ExecuteScalar());
    }

    public void Dispose()
    {
        _window.Dispose();
        _lab.Dispose();
    }
}
