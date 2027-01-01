using System.Text.Json.Nodes;
using AimranDataScienceLab.Engine.Data;

namespace AIMRAN_Data_Science_Lab.Services.Agent;

public sealed record ActivityEntry(string Id, string Client, string Tool, string Title, string Summary, string Arguments,
    LabCallState State, string? Message, DateTimeOffset StartedAt, bool CanUndo, bool Undone);

/// <summary>What AI did or tried to do in the lab.</summary>
public sealed class ActivityLog
{
    private readonly SqliteConnectionFactory _db;
    private readonly TimeProvider _clock;

    public ActivityLog(SqliteConnectionFactory db, TimeProvider clock)
    {
        (_db, _clock) = (db, clock);
        db.Execute("UPDATE agent_activity SET state = 'Failed', message = 'The lab was closed before this finished.', finished_at = $0 WHERE finished_at IS NULL", Now);
        db.Execute("DELETE FROM agent_activity WHERE started_at < $0", (clock.GetUtcNow() - TimeSpan.FromDays(30)).ToString("O"));
    }

    private string Now => _clock.GetUtcNow().ToString("O");

    public IReadOnlyList<ActivityEntry> Recent(Guid userId, int count) => _db.Query("""
        SELECT a.id, a.client, a.tool, a.title, a.summary, a.arguments, a.state, a.message, a.started_at,
               u.id IS NOT NULL AND u.undone_at IS NULL AND a.finished_at IS NOT NULL, u.undone_at IS NOT NULL
        FROM agent_activity a LEFT JOIN agent_undo u ON u.id = a.id
        WHERE a.user_id = $0 ORDER BY a.started_at DESC, a.rowid DESC LIMIT $1
        """, row => new ActivityEntry(row.GetString(0), row.GetString(1), row.GetString(2), row.GetString(3), row.GetString(4), row.GetString(5),
            Enum.Parse<LabCallState>(row.GetString(6)), row.IsDBNull(7) ? null : row.GetString(7), DateTimeOffset.Parse(row.GetString(8)),
            row.GetBoolean(9), row.GetBoolean(10)), userId.ToString(), count);

    internal void Opened(LabCall call) => Add(call.Id, call.Caller, call.Tool, call.Summary, call.Arguments, call.State);

    internal void Approved(string id) => _db.Execute("UPDATE agent_activity SET state = 'Running' WHERE id = $0", id);

    internal void Ended(LabCall call) => End(call.Id, call.State, call.Result!.Text);

    internal void Refused(LabCaller caller, LabTool tool, LabArguments arguments, string reason)
    {
        var id = Guid.NewGuid().ToString("N")[..12];
        Add(id, caller, tool, tool.Title, arguments, LabCallState.Failed);
        End(id, LabCallState.Failed, reason);
    }

    private void Add(string id, LabCaller caller, LabTool tool, string summary, LabArguments arguments, LabCallState state) => _db.Execute("""
        INSERT INTO agent_activity(id, user_id, client, tool, title, summary, arguments, state, started_at)
        VALUES ($0, $1, $2, $3, $4, $5, $6, $7, $8)
        """, id, caller.UserId.ToString(), caller.Client, tool.Name, tool.Title, summary, Shorten(arguments), state.ToString(), Now);

    private void End(string id, LabCallState state, string message) => _db.Execute(
        "UPDATE agent_activity SET state = $1, message = $2, finished_at = $3 WHERE id = $0", id, state.ToString(), Cut(message, 1_000), Now);

    private static string Shorten(LabArguments arguments)
    {
        if (arguments.Json.Length <= 2_000) return arguments.Json;
        var values = JsonNode.Parse(arguments.Json)!.AsObject();
        foreach (var name in values.Select(v => v.Key).ToList())
            if (values[name]!.ToJsonString() is { Length: > 300 } text) values[name] = Cut(text, 300);
        return Cut(values.ToJsonString(), 4_000);
    }

    private static string Cut(string text, int length) => text.Length <= length ? text : text[..length] + "…";
}
