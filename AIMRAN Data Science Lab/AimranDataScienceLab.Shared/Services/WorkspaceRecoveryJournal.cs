using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.JSInterop;

namespace AIMRAN_Data_Science_Lab.Services;

/// <summary>
/// Per-layout recovery bridge. Neither an account id nor a path supplied by
/// JavaScript can select a user's server journal.
/// </summary>
public sealed class WorkspaceRecoveryJournal
{
    private AuthenticationStateProvider? _identity;
    private string? _owner;
    private string? _scope;
    private const int MaxBytes = 8 * 1024 * 1024;

    private static string Hash(string input) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(input)));

    public async Task<string> InitializeAsync(IServiceProvider services, string project)
    {
        _identity = null;
        _owner = _scope = null;
        var local = "local-" + Hash(project);
        try
        {
            var provider = services.GetService<AuthenticationStateProvider>();
            if (provider is null) return local;

            // Refuse server recovery when a host supplies a process-wide provider.
            await using var other = services.CreateAsyncScope();
            var shared = ReferenceEquals(provider,
                other.ServiceProvider.GetService<AuthenticationStateProvider>());
            if (shared)
            {
                // Partition local history when an account is present. No
                // application identity or project id goes into a filesystem path.
                var hint = await SubjectAsync(provider);
                return hint is null ? local : "local-" + Hash(hint + "|" + project);
            }

            if (await SubjectAsync(provider) is not { } owner) return local;
            _owner = owner;
            _identity = provider;
            return _scope = "hybrid-" + Hash(owner + "|" + project);
        }
        catch (Exception)
        {
            // Missing identity services must never block local editing.
            return local;
        }
    }

    private static async Task<string?> SubjectAsync(AuthenticationStateProvider provider)
    {
        var principal = (await provider.GetAuthenticationStateAsync()).User;
        if (principal.Identity is not ClaimsIdentity { IsAuthenticated: true } identity)
            return null;
        var id = identity.FindFirst(ClaimTypes.NameIdentifier) ?? identity.FindFirst("sub");
        if (id is null || string.IsNullOrWhiteSpace(id.Value)) return null;
        return Hash(JsonSerializer.Serialize(new[] { identity.AuthenticationType, id.Issuer, id.Value }));
    }

    private async Task<bool> AuthorizedAsync() =>
        _scope is not null && _owner is not null && _identity is not null &&
        await SubjectAsync(_identity) == _owner;

    private SqliteConnection OpenJournal()
    {
        var root = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrEmpty(root)) throw new IOException("No private storage available.");
        var folder = Path.Combine(root, "AIMRAN", "Recovery");
        Directory.CreateDirectory(folder);
        var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(folder, _scope + ".db"),
            Pooling = false
        }.ToString());
        try
        {
            db.Open();
            using var command = db.CreateCommand();
            command.CommandText = """
                CREATE TABLE IF NOT EXISTS drafts(
                    id TEXT PRIMARY KEY, saved INTEGER NOT NULL, expires INTEGER NOT NULL,
                    body BLOB NOT NULL);
                DELETE FROM drafts WHERE expires <= $now;
                """;
            command.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            command.ExecuteNonQuery();
            return db;
        }
        catch
        {
            db.Dispose();
            throw;
        }
    }

    [JSInvokable]
    public async Task<object[]> ListRevisions()
    {
        if (!await AuthorizedAsync()) return [];
        using var db = OpenJournal();
        using var command = db.CreateCommand();
        command.CommandText = "SELECT id, saved, expires FROM drafts ORDER BY saved DESC LIMIT 256";
        using var reader = command.ExecuteReader();
        var list = new List<object>();
        while (reader.Read())
            list.Add(new { id = reader.GetString(0), saved = reader.GetInt64(1), expires = reader.GetInt64(2) });
        return list.ToArray();
    }

    [JSInvokable]
    public async Task<DotNetStreamReference?> ReadRevision(string id)
    {
        if (!Guid.TryParseExact(id, "D", out _) || !await AuthorizedAsync()) return null;
        using var db = OpenJournal();
        using var command = db.CreateCommand();
        command.CommandText = "SELECT body FROM drafts WHERE id = $id";
        command.Parameters.AddWithValue("$id", id);
        return command.ExecuteScalar() is byte[] bytes
            ? new DotNetStreamReference(new MemoryStream(bytes, writable: false))
            : null;
    }

    [JSInvokable]
    public async Task<bool> StoreRevision(string id, long saved, int days, IJSStreamReference source)
    {
        await using var streamReference = source;
        if (!Guid.TryParseExact(id, "D", out _) || days is < 1 or > 3650 ||
            source.Length is <= 0 or > MaxBytes || !await AuthorizedAsync()) return false;

        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        long lifetime = days * 86_400_000L;
        if (saved > now + 300_000L || saved <= now - lifetime) return false;
        await using var stream = await source.OpenReadStreamAsync(MaxBytes);
        using var buffer = new MemoryStream();
        await stream.CopyToAsync(buffer);
        if (buffer.Length != source.Length || !await AuthorizedAsync()) return false;
        var bytes = buffer.ToArray();
        using var json = JsonDocument.Parse(bytes);
        if (json.RootElement.ValueKind != JsonValueKind.Object ||
            !json.RootElement.TryGetProperty("docs", out var docs) ||
            docs.ValueKind != JsonValueKind.Array) return false;

        using var db = OpenJournal();
        using var transaction = db.BeginTransaction();
        using var command = db.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO drafts (id, saved, expires, body)
                VALUES ($id, $saved, $expires, $body)
                ON CONFLICT(id) DO NOTHING;
            SELECT body = $body FROM drafts WHERE id = $id;
            """;
        command.Parameters.AddWithValue("$id", id);
        command.Parameters.AddWithValue("$saved", saved);
        command.Parameters.AddWithValue("$expires", saved + lifetime);
        command.Parameters.AddWithValue("$body", bytes);
        var confirmed = Convert.ToInt64(command.ExecuteScalar()) == 1;
        if (confirmed) transaction.Commit();
        return confirmed;
    }
}
