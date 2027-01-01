using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using AimranDataScienceLab.Engine.Data;

namespace AIMRAN_Data_Science_Lab.Services.Agent.Mcp;

/// <summary>An outside tool, such as Codex, that may act in the lab for one person.</summary>
public sealed record LabConnection(string Id, Guid UserId, string App, DateTime CreatedAt, DateTime? LastUsedAt);

/// <summary>The tools a person connected. Each has its own secret, and only the secret's hash is kept.</summary>
public sealed class LabConnections(SqliteConnectionFactory db, TimeProvider time)
{
    private const string Columns = "SELECT id, user_id, app, created_at, last_used_at FROM agent_connections WHERE revoked_at IS NULL";

    /// <summary>Connects a tool. The secret can't be read again later.</summary>
    public (LabConnection Connection, string Token) Create(Guid userId, string app)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(app);
        var token = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        var connection = new LabConnection(Guid.NewGuid().ToString("N"), userId, app.Trim(), Now, null);
        db.Execute("INSERT INTO agent_connections (id, user_id, app, token_hash, created_at) VALUES ($0, $1, $2, $3, $4)",
            connection.Id, userId.ToString(), connection.App, Hash(token), Text(connection.CreatedAt));
        return (connection, token);
    }

    public LabConnection? Find(string token)
    {
        if (db.Query($"{Columns} AND token_hash = $0", Read, Hash(token)) is not [var connection]) return null;
        if (connection.LastUsedAt is not { } last || Now - last > TimeSpan.FromMinutes(1))
            db.Execute("UPDATE agent_connections SET last_used_at = $0 WHERE id = $1", Text(Now), connection.Id);
        return connection;
    }

    public IReadOnlyList<LabConnection> List(Guid userId) => db.Query($"{Columns} AND user_id = $0 ORDER BY created_at DESC", Read, userId.ToString());

    public bool Any() => db.Query($"{Columns} LIMIT 1", Read).Count > 0;

    public void Revoke(Guid userId, string id) =>
        db.Execute("UPDATE agent_connections SET revoked_at = $0 WHERE id = $1 AND user_id = $2", Text(Now), id, userId.ToString());

    private DateTime Now => time.GetUtcNow().UtcDateTime;
    private static string Text(DateTime value) => value.ToString("O", CultureInfo.InvariantCulture);
    private static DateTime Time(string value) => DateTime.Parse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
    private static string Hash(string token) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(token)));

    private static LabConnection Read(Microsoft.Data.Sqlite.SqliteDataReader row) => new(
        row.GetString(0), Guid.Parse(row.GetString(1)), row.GetString(2), Time(row.GetString(3)), row.IsDBNull(4) ? null : Time(row.GetString(4)));
}
