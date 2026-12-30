using System.Text.Json;
using AimranDataScienceLab.Engine.Data;
using AimranDataScienceLab.Gateway;
using AIMRAN_Data_Science_Lab.Models;
using AIMRAN_Data_Science_Lab.Services.Data;

namespace AIMRAN_Data_Science_Lab.Services.Sqlite;

/// <summary>
/// SQLite-backed implementation of the dataset service.
/// </summary>
public sealed class SqliteDatasetService : IDatasetService
{
    private readonly SqliteConnectionFactory _db;
    private readonly JsonSerializerOptions _jsonOptions = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    private readonly LabWorkspace _workspace;
    private readonly object _numbering = new();
    private readonly IPythonEngineClient _engine;

    public SqliteDatasetService(SqliteConnectionFactory db, LabWorkspace workspace, IPythonEngineClient engine)
    {
        _db = db;
        _workspace = workspace;
        _engine = engine;
    }

    public Task<IReadOnlyList<Dataset>> GetAllAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        using var conn = _db.CreateConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT * FROM datasets ORDER BY created_at DESC;";

        var datasets = new List<Dataset>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            datasets.Add(MapDataset(reader));
        }

        return Task.FromResult<IReadOnlyList<Dataset>>(datasets);
    }

    public Task<Dataset?> GetByIdAsync(Guid id, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        using var conn = _db.CreateConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT * FROM datasets WHERE id = $id;";
        cmd.Parameters.AddWithValue("$id", id.ToString());

        using var reader = cmd.ExecuteReader();
        return Task.FromResult(reader.Read() ? MapDataset(reader) : null);
    }

    public async Task<Dataset> CreateAsync(string name, string filePath, string? description = null, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);

        var dataset = await ReadFileAsync(
            new Dataset { Name = name, Description = description, FilePath = filePath, CreatedAt = DateTime.UtcNow },
            cancellationToken);
        InsertDataset(dataset);
        return dataset;
    }

    public Task<Dataset> ImportFromFileAsync(string sourceFilePath, string? name = null, CancellationToken cancellationToken = default) =>
        CreateAsync(name ?? Path.GetFileNameWithoutExtension(sourceFilePath.Trim().Trim('"')), sourceFilePath, cancellationToken: cancellationToken);

    public Task DeleteAsync(Guid id, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        using var conn = _db.CreateConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM datasets WHERE id = $id;";
        cmd.Parameters.AddWithValue("$id", id.ToString());
        cmd.ExecuteNonQuery();

        return Task.CompletedTask;
    }

    public async Task<Dataset> CreateVersionAsync(Guid datasetId, string newFilePath, CancellationToken cancellationToken = default)
    {
        var existing = await GetByIdAsync(datasetId, cancellationToken)
            ?? throw new InvalidOperationException($"Dataset {datasetId} not found.");

        var version = await ReadFileAsync(existing with
        {
            Id = Guid.NewGuid(),
            FilePath = newFilePath,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow
        }, cancellationToken);
        lock (_numbering)
        {
            version = version with { Version = LatestVersion(existing.Name) + 1 };
            InsertDataset(version);
        }
        return version;
    }

    public async Task<DatasetPreview> GetPreviewAsync(Guid id, int rowCount = 100, CancellationToken cancellationToken = default)
    {
        var dataset = await GetByIdAsync(id, cancellationToken)
            ?? throw new InvalidOperationException($"Dataset {id} not found.");

        if (TableReader.CanRead(dataset.FilePath))
        {
            var table = await TableReader.ReadAsync(dataset.FilePath, rowCount, cancellationToken);
            return new DatasetPreview { Columns = table.Columns, Rows = table.Rows, TotalRows = table.TotalRows };
        }
        var preview = await _engine.PreviewTableAsync(dataset.FilePath, rowCount, cancellationToken);
        return new DatasetPreview { Columns = preview.Columns, Rows = preview.Rows, TotalRows = preview.TotalRows };
    }

    /// <summary>
    /// Reads the whole file before anything is recorded, and fills in what it holds. A file from elsewhere is
    /// copied into the workspace, because the engines and AI may only open files there. A table that other
    /// programs would read differently is copied as plain CSV. The original is never changed.
    /// </summary>
    private async Task<Dataset> ReadFileAsync(Dataset dataset, CancellationToken cancellationToken)
    {
        // "Copy as path" in Windows adds quotes.
        var source = Path.GetFullPath(dataset.FilePath.Trim().Trim('"'), _workspace.Root);
        var extension = Path.GetExtension(source).ToLowerInvariant();
        var readable = TableReader.CanRead(source);
        if (!readable && extension is not (".parquet" or ".xlsx")) throw new InvalidDataException(TableReader.SupportedTypes);
        TableReader.CheckSize(source);

        var table = readable ? await TableReader.ReadAsync(source, 0, cancellationToken) : null;
        var standard = table?.IsStandard ?? true;
        var path = standard && _workspace.Contains(source)
            ? source
            : _workspace.NewFile("datasets", dataset.Name, standard ? extension : ".csv");
        try
        {
            if (!standard)
            {
                var all = await TableReader.ReadAsync(source, int.MaxValue, cancellationToken);
                await TableReader.WriteCsvAsync(path, all.Columns, all.Rows, cancellationToken);
            }
            else if (path != source)
            {
                File.Copy(source, path);
                new FileInfo(path).IsReadOnly = false;
            }

            var (rows, columns) = (table?.TotalRows ?? 0, table?.Columns.Count ?? 0);
            if (table is null)
            {
                var preview = await _engine.PreviewTableAsync(path, 0, cancellationToken);
                (rows, columns) = (preview.TotalRows, preview.Columns.Count);
            }
            return dataset with
            {
                FilePath = path,
                SizeBytes = new FileInfo(path).Length,
                Format = GetFormatFromExtension(Path.GetExtension(path)),
                RowCount = rows,
                ColumnCount = columns
            };
        }
        catch
        {
            _workspace.Discard(path);
            throw;
        }
    }

    private int LatestVersion(string name)
    {
        using var conn = _db.CreateConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COALESCE(MAX(version), 0) FROM datasets WHERE name = $name;";
        cmd.Parameters.AddWithValue("$name", name);
        return Convert.ToInt32(cmd.ExecuteScalar());
    }

    private void InsertDataset(Dataset dataset)
    {
        using var conn = _db.CreateConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO datasets (id, name, description, file_path, size_bytes, row_count, column_count,
                                  format, created_at, updated_at, version, storage_location, azure_blob_url, tags)
            VALUES ($id, $name, $desc, $path, $size, $rows, $cols,
                    $fmt, $created, $updated, $ver, $loc, $blob, $tags);
            """;
        cmd.Parameters.AddWithValue("$id", dataset.Id.ToString());
        cmd.Parameters.AddWithValue("$name", dataset.Name);
        cmd.Parameters.AddWithValue("$desc", (object?)dataset.Description ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$path", dataset.FilePath);
        cmd.Parameters.AddWithValue("$size", dataset.SizeBytes);
        cmd.Parameters.AddWithValue("$rows", dataset.RowCount);
        cmd.Parameters.AddWithValue("$cols", dataset.ColumnCount);
        cmd.Parameters.AddWithValue("$fmt", dataset.Format.ToString());
        cmd.Parameters.AddWithValue("$created", dataset.CreatedAt.ToString("O"));
        cmd.Parameters.AddWithValue("$updated", dataset.UpdatedAt?.ToString("O") ?? (object)DBNull.Value);
        cmd.Parameters.AddWithValue("$ver", dataset.Version);
        cmd.Parameters.AddWithValue("$loc", dataset.StorageLocation.ToString());
        cmd.Parameters.AddWithValue("$blob", (object?)dataset.AzureBlobUrl ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$tags", JsonSerializer.Serialize(dataset.Tags, _jsonOptions));
        cmd.ExecuteNonQuery();
    }

    private Dataset MapDataset(Microsoft.Data.Sqlite.SqliteDataReader reader)
    {
        var tagsJson = reader.IsDBNull(reader.GetOrdinal("tags")) ? "[]" : reader.GetString(reader.GetOrdinal("tags"));
        var tags = JsonSerializer.Deserialize<List<string>>(tagsJson, _jsonOptions) ?? [];

        return new Dataset
        {
            Id = Guid.Parse(reader.GetString(reader.GetOrdinal("id"))),
            Name = reader.GetString(reader.GetOrdinal("name")),
            Description = reader.IsDBNull(reader.GetOrdinal("description")) ? null : reader.GetString(reader.GetOrdinal("description")),
            FilePath = reader.GetString(reader.GetOrdinal("file_path")),
            SizeBytes = reader.GetInt64(reader.GetOrdinal("size_bytes")),
            RowCount = reader.GetInt32(reader.GetOrdinal("row_count")),
            ColumnCount = reader.GetInt32(reader.GetOrdinal("column_count")),
            Format = Enum.Parse<DatasetFormat>(reader.GetString(reader.GetOrdinal("format"))),
            CreatedAt = DateTime.Parse(reader.GetString(reader.GetOrdinal("created_at"))),
            UpdatedAt = reader.IsDBNull(reader.GetOrdinal("updated_at")) ? null : DateTime.Parse(reader.GetString(reader.GetOrdinal("updated_at"))),
            Version = reader.GetInt32(reader.GetOrdinal("version")),
            StorageLocation = Enum.Parse<DatasetStorageLocation>(reader.GetString(reader.GetOrdinal("storage_location"))),
            AzureBlobUrl = reader.IsDBNull(reader.GetOrdinal("azure_blob_url")) ? null : reader.GetString(reader.GetOrdinal("azure_blob_url")),
            Tags = tags
        };
    }

    private static DatasetFormat GetFormatFromExtension(string extension) => extension.ToLowerInvariant() switch
    {
        ".csv" => DatasetFormat.Csv,
        ".parquet" => DatasetFormat.Parquet,
        ".json" => DatasetFormat.Json,
        ".xlsx" => DatasetFormat.Excel,
        _ => DatasetFormat.Csv
    };
}
