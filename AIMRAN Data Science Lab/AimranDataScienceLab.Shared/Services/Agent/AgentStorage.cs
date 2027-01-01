using AimranDataScienceLab.Engine.Data;
using Microsoft.Data.Sqlite;

namespace AIMRAN_Data_Science_Lab.Services.Agent;

internal static class AgentStorage
{
    public static int Execute(this SqliteConnectionFactory db, string sql, params object?[] values)
    {
        using var connection = db.CreateConnection();
        using var command = Command(connection, sql, values);
        return command.ExecuteNonQuery();
    }

    public static List<T> Query<T>(this SqliteConnectionFactory db, string sql, Func<SqliteDataReader, T> read, params object?[] values)
    {
        using var connection = db.CreateConnection();
        using var command = Command(connection, sql, values);
        using var reader = command.ExecuteReader();
        var rows = new List<T>();
        while (reader.Read()) rows.Add(read(reader));
        return rows;
    }

    private static SqliteCommand Command(SqliteConnection connection, string sql, object?[] values)
    {
        var command = connection.CreateCommand();
        command.CommandText = sql;
        for (var i = 0; i < values.Length; i++) command.Parameters.AddWithValue("$" + i, values[i] ?? DBNull.Value);
        return command;
    }
}
