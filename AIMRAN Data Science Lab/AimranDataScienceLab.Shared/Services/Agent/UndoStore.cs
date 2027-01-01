using System.Security.Cryptography;
using System.Text.Json;
using AimranDataScienceLab.Engine.Data;

namespace AIMRAN_Data_Science_Lab.Services.Agent;

/// <param name="Kind">"file", or the kind of record that was created: dataset, project or experiment.</param>
/// <param name="Target">The file's full path or the record's id.</param>
/// <param name="Backup">The copy of the file from before the change. Null when there was no file.</param>
/// <param name="After">The file's fingerprint after the change. Null when the change removed it.</param>
internal sealed record UndoStep(string Kind, string Target, string? Backup = null, string? After = null);

/// <summary>Keeps what is needed to take back what AI changed. It is on disk before the change is made.</summary>
public sealed class UndoStore(SqliteConnectionFactory db, LabWorkspace workspace, TimeProvider clock,
    IDatasetService datasets, IProjectService projects, IExperimentService experiments, LabChanges changes)
{
    private static readonly TimeSpan KeepFor = TimeSpan.FromDays(30);
    private readonly string _folder = Path.Combine(Path.GetDirectoryName(db.DatabasePath)!, "undo");

    internal UndoScope Begin(string callId, Guid userId)
    {
        try
        {
            Prune();
            Directory.CreateDirectory(Path.Combine(_folder, callId));
            db.Execute("INSERT INTO agent_undo(id, user_id, created_at, steps) VALUES ($0, $1, $2, '[]')", callId, userId.ToString(), clock.GetUtcNow().ToString("O"));
        }
        catch (Exception error)
        {
            throw NotStored(error);
        }
        return new UndoScope(this, workspace, callId, Path.Combine(_folder, callId));
    }

    internal void Save(string id, IReadOnlyList<UndoStep> steps)
    {
        try { db.Execute("UPDATE agent_undo SET steps = $1 WHERE id = $0", id, JsonSerializer.Serialize(steps)); }
        catch (Exception error) { throw NotStored(error); }
    }

    internal void Drop(string id)
    {
        db.Execute("DELETE FROM agent_undo WHERE id = $0", id);
        if (Directory.Exists(Path.Combine(_folder, id))) Directory.Delete(Path.Combine(_folder, id), recursive: true);
    }

    /// <summary>Takes back one call. Nothing is touched if anything it changed has been changed again since.</summary>
    public async Task UndoAsync(Guid userId, string id)
    {
        var steps = db.Query("SELECT steps FROM agent_undo WHERE id = $0 AND user_id = $1 AND undone_at IS NULL", row => row.GetString(0), id, userId.ToString())
            .Select(json => JsonSerializer.Deserialize<List<UndoStep>>(json)!).FirstOrDefault()
            ?? throw new InvalidOperationException("There is nothing to undo here. It was undone already, or it is more than 30 days old.");
        foreach (var step in steps) await CheckAsync(step);

        if (db.Execute("UPDATE agent_undo SET undone_at = $1 WHERE id = $0 AND undone_at IS NULL", id, clock.GetUtcNow().ToString("O")) != 1)
            throw new InvalidOperationException("This was undone already.");
        try
        {
            await RevertAsync(steps);
        }
        catch
        {
            db.Execute("UPDATE agent_undo SET undone_at = NULL WHERE id = $0", id);
            throw;
        }
        finally { changes.Tell(); }
    }

    internal async Task RevertAsync(IReadOnlyList<UndoStep> steps)
    {
        // Records first: deleting a file can be put right, a record that points at nothing is a broken dataset.
        foreach (var step in steps.Where(s => s.Kind != "file").Reverse())
        {
            var id = Guid.Parse(step.Target);
            await (step.Kind switch
            {
                "dataset" => datasets.DeleteAsync(id),
                "project" => projects.DeleteAsync(id),
                _ => experiments.DeleteAsync(id)
            });
        }
        foreach (var step in steps.Where(s => s.Kind == "file").Reverse())
        {
            var path = workspace.Resolve(step.Target);
            if (step.Backup is null)
            {
                File.Delete(path);
                continue;
            }
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.Copy(step.Backup, path, overwrite: true);
        }
    }

    private async Task CheckAsync(UndoStep step)
    {
        if (step.Kind == "file")
        {
            var path = workspace.Resolve(step.Target);
            if (Fingerprint(path) != step.After)
                throw new InvalidOperationException($"{workspace.Relative(path)} was changed again after this, so undoing would lose that newer work.");
            if (step.Backup is not null && !File.Exists(step.Backup))
                throw new InvalidOperationException($"The saved copy of {workspace.Relative(path)} is gone, so this can't be undone.");
            return;
        }

        var id = Guid.Parse(step.Target);
        var used = step.Kind switch
        {
            "dataset" when (await experiments.GetAllAsync()).Any(e => e.DatasetId == id) => (await datasets.GetByIdAsync(id))?.Name,
            "project" when (await experiments.GetByProjectAsync(id)).Count > 0 => (await projects.GetByIdAsync(id))?.Name,
            "experiment" when await experiments.GetByIdAsync(id) is { Runs.Count: > 0 } experiment => experiment.Name,
            _ => null
        };
        if (used is not null) throw new InvalidOperationException($"{used} is in use by newer work, so this can't be undone. Delete that work first.");
    }

    internal static string? Fingerprint(string path)
    {
        if (!File.Exists(path)) return null;
        using var file = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(file));
    }

    private void Prune()
    {
        var before = (clock.GetUtcNow() - KeepFor).ToString("O");
        foreach (var id in db.Query("SELECT id FROM agent_undo WHERE created_at < $0", row => row.GetString(0), before)) Drop(id);
    }

    internal static InvalidOperationException NotStored(Exception error) =>
        new($"Nothing was changed, because the undo copy couldn't be saved: {error.Message}", error);
}

/// <summary>What one call changes. A tool reports each change here so that it can be undone.</summary>
public sealed class UndoScope
{
    private const long LargestFile = 64L * 1024 * 1024;
    private readonly UndoStore _store;
    private readonly LabWorkspace _workspace;
    private readonly string _id;
    private readonly string _folder;
    private readonly List<UndoStep> _steps = [];

    internal UndoScope(UndoStore store, LabWorkspace workspace, string id, string folder) =>
        (_store, _workspace, _id, _folder) = (store, workspace, id, folder);

    /// <summary>Call before writing, replacing or deleting a file. If this throws, don't make the change.</summary>
    public void BeforeChange(string path)
    {
        path = _workspace.Resolve(path);
        if (_steps.Any(s => s.Kind == "file" && s.Target == path)) return;
        string? backup = null;
        if (File.Exists(path))
        {
            if (new FileInfo(path).Length > LargestFile)
                throw new InvalidOperationException($"{_workspace.Relative(path)} is larger than 64 MB, so the change couldn't be undone. Nothing was changed.");
            backup = Path.Combine(_folder, _steps.Count.ToString());
            try { File.Copy(path, backup); }
            catch (Exception error) { throw UndoStore.NotStored(error); }
        }
        Add(new UndoStep("file", path, backup));
    }

    /// <summary>A file that the call has just made under a name nothing had before.</summary>
    public void Added(string path) => Add(new UndoStep("file", _workspace.Resolve(path)));

    /// <summary>A dataset, project or experiment that the call has just created.</summary>
    public void Created(string kind, Guid id) => Add(new UndoStep(kind, id.ToString()));

    private void Add(UndoStep step)
    {
        _steps.Add(step);
        _store.Save(_id, _steps);
    }

    /// <summary>Notes how things were left. True when there is something to undo.</summary>
    internal bool Finish()
    {
        for (var i = 0; i < _steps.Count; i++)
            if (_steps[i].Kind == "file") _steps[i] = _steps[i] with { After = UndoStore.Fingerprint(_steps[i].Target) };
        _steps.RemoveAll(s => s.Kind == "file" && s.After == (s.Backup is null ? null : UndoStore.Fingerprint(s.Backup)));
        if (_steps.Count == 0) _store.Drop(_id);
        else _store.Save(_id, _steps);
        return _steps.Count > 0;
    }

    /// <summary>Takes everything back at once, for when the undo record itself can't be saved.</summary>
    internal Task RevertAsync() => _store.RevertAsync(_steps);
}
