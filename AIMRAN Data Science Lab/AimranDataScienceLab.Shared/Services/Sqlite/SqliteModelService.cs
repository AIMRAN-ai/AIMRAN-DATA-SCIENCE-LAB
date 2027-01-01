using System.Text.Json;
using System.Text.RegularExpressions;
using AimranDataScienceLab.Engine.Data;
using AimranDataScienceLab.Gateway;
using AIMRAN_Data_Science_Lab.Models;

namespace AIMRAN_Data_Science_Lab.Services.Sqlite;

/// <summary>
/// SQLite-backed implementation of the model service.
/// </summary>
public sealed class SqliteModelService : IModelService
{
    private readonly SqliteConnectionFactory _db;
    private readonly JsonSerializerOptions _jsonOptions = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    private readonly IDatasetService _datasets;
    private readonly IPythonEngineClient _engine;
    private readonly LabWorkspace _workspace;
    private readonly object _numbering = new();

    public SqliteModelService(SqliteConnectionFactory db, IDatasetService datasets, IPythonEngineClient engine, LabWorkspace workspace)
    {
        _db = db;
        _datasets = datasets;
        _engine = engine;
        _workspace = workspace;
    }

    public Task<IReadOnlyList<MlModel>> GetAllAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        using var conn = _db.CreateConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT * FROM models ORDER BY created_at DESC;";

        var models = new List<MlModel>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            models.Add(MapModel(reader));
        }

        return Task.FromResult<IReadOnlyList<MlModel>>(models);
    }

    public Task<MlModel?> GetByIdAsync(Guid id, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        using var conn = _db.CreateConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT * FROM models WHERE id = $id;";
        cmd.Parameters.AddWithValue("$id", id.ToString());

        using var reader = cmd.ExecuteReader();
        return Task.FromResult(reader.Read() ? MapModel(reader) : null);
    }

    public Task<MlModel> RegisterAsync(
        string name,
        Guid experimentId,
        string algorithm,
        string framework,
        string filePath,
        IDictionary<string, double>? metrics = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentException.ThrowIfNullOrWhiteSpace(algorithm);
        ArgumentException.ThrowIfNullOrWhiteSpace(framework);
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        cancellationToken.ThrowIfCancellationRequested();

        var fileInfo = new FileInfo(filePath);
        var metricsDict = metrics is not null
            ? new Dictionary<string, double>(metrics).AsReadOnly()
            : new Dictionary<string, double>().AsReadOnly();

        var model = new MlModel
        {
            Name = name,
            ExperimentId = experimentId,
            Algorithm = algorithm,
            Framework = framework,
            FilePath = filePath,
            SizeBytes = fileInfo.Exists ? fileInfo.Length : 0,
            Status = ModelStatus.Registered,
            PerformanceMetrics = metricsDict,
            CreatedAt = DateTime.UtcNow
        };

        return RegisterAsync(model, cancellationToken);
    }

    public Task<MlModel> RegisterAsync(MlModel model, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_numbering)
        {
            using (var conn = _db.CreateConnection())
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "SELECT COALESCE(MAX(version), 0) + 1 FROM models WHERE name = $name;";
                cmd.Parameters.AddWithValue("$name", model.Name);
                model = model with { Version = Convert.ToInt32(cmd.ExecuteScalar()) };
            }
            InsertModel(model);
        }
        return Task.FromResult(model);
    }

    public async Task<MlModel> CreateVersionAsync(Guid modelId, string newFilePath, CancellationToken cancellationToken = default)
    {
        var existing = await GetByIdAsync(modelId, cancellationToken)
            ?? throw new InvalidOperationException($"Model {modelId} not found.");

        var fileInfo = new FileInfo(newFilePath);
        var newModel = existing with
        {
            Id = Guid.NewGuid(),
            FilePath = newFilePath,
            SizeBytes = fileInfo.Exists ? fileInfo.Length : 0,
            Status = ModelStatus.Registered,
            CreatedAt = DateTime.UtcNow,
            // These describe the old file.
            PerformanceMetrics = new Dictionary<string, double>(),
            Hyperparameters = new Dictionary<string, object>(),
            IsDeployed = false,
            DeploymentEndpoint = null
        };

        return await RegisterAsync(newModel, cancellationToken);
    }

    public Task DeleteAsync(Guid id, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        using var conn = _db.CreateConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM models WHERE id = $id;";
        cmd.Parameters.AddWithValue("$id", id.ToString());
        cmd.ExecuteNonQuery();

        return Task.CompletedTask;
    }

    public async Task<ModelTestResult> TestAsync(Guid modelId, Guid testDatasetId, CancellationToken cancellationToken = default)
    {
        var model = await GetByIdAsync(modelId, cancellationToken)
            ?? throw new InvalidOperationException("That model is no longer in the lab.");
        if (!Regex.IsMatch(model.FilePath, @"\A[a-f0-9]{32}\.skops\z"))
            throw new InvalidOperationException($"{model.Name} was registered from a file. Only models trained in the lab can be tested here.");
        var dataset = await _datasets.GetByIdAsync(testDatasetId, cancellationToken)
            ?? throw new InvalidOperationException("That dataset is no longer in the lab.");
        var result = await _engine.EvaluateModelAsync(model.FilePath, _workspace.FileOf(dataset), cancellationToken);
        return new ModelTestResult { ModelId = modelId, DatasetId = testDatasetId, Metrics = result.Metrics, Rows = result.TestSampleCount, Warning = WarningFor(model, dataset) };
    }

    /// <summary>A model looks better than it is on rows that it learned from.</summary>
    private string? WarningFor(MlModel model, Dataset tested)
    {
        using var conn = _db.CreateConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT d.id, d.name FROM experiments e JOIN datasets d ON d.id = e.dataset_id WHERE e.id = $id;";
        cmd.Parameters.AddWithValue("$id", model.ExperimentId.ToString());
        using var learnedFrom = cmd.ExecuteReader();
        if (!learnedFrom.Read() || learnedFrom.GetString(1) != tested.Name) return null;
        return (learnedFrom.GetString(0) == tested.Id.ToString()
            ? "The model learned from rows in this data, so its scores on it are too good."
            : "This is another version of the data that the model learned from, so its scores on it may be too good.")
            + " Go by the scores on unseen rows, which were kept back in training.";
    }

    public async Task<MlModel> SetStatusAsync(Guid id, ModelStatus status, CancellationToken cancellationToken = default)
    {
        var model = await GetByIdAsync(id, cancellationToken)
            ?? throw new InvalidOperationException("That model is no longer in the lab.");
        using var conn = _db.CreateConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE models SET status = $status WHERE id = $id;";
        cmd.Parameters.AddWithValue("$id", id.ToString());
        cmd.Parameters.AddWithValue("$status", status.ToString());
        cmd.ExecuteNonQuery();
        return model with { Status = status };
    }

    public async Task<MlModel> DeployAsync(Guid modelId, string endpoint, CancellationToken cancellationToken = default)
    {
        var existing = await GetByIdAsync(modelId, cancellationToken)
            ?? throw new InvalidOperationException($"Model {modelId} not found.");

        var updated = existing with
        {
            Status = ModelStatus.Deployed,
            IsDeployed = true,
            DeploymentEndpoint = endpoint
        };

        using var conn = _db.CreateConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE models SET status = $status, is_deployed = 1, deployment_endpoint = $ep WHERE id = $id;";
        cmd.Parameters.AddWithValue("$id", modelId.ToString());
        cmd.Parameters.AddWithValue("$status", updated.Status.ToString());
        cmd.Parameters.AddWithValue("$ep", endpoint);
        cmd.ExecuteNonQuery();

        return updated;
    }

    private void InsertModel(MlModel model)
    {
        using var conn = _db.CreateConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO models (id, name, description, experiment_id, algorithm, framework, version,
                                file_path, size_bytes, created_at, status, performance_metrics,
                                hyperparameters, azure_ml_model_id, is_deployed, deployment_endpoint)
            VALUES ($id, $name, $desc, $eid, $algo, $fw, $ver,
                    $path, $size, $created, $status, $metrics,
                    $params, $azure, $deployed, $endpoint);
            """;
        cmd.Parameters.AddWithValue("$id", model.Id.ToString());
        cmd.Parameters.AddWithValue("$name", model.Name);
        cmd.Parameters.AddWithValue("$desc", (object?)model.Description ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$eid", model.ExperimentId.ToString());
        cmd.Parameters.AddWithValue("$algo", model.Algorithm);
        cmd.Parameters.AddWithValue("$fw", model.Framework);
        cmd.Parameters.AddWithValue("$ver", model.Version);
        cmd.Parameters.AddWithValue("$path", model.FilePath);
        cmd.Parameters.AddWithValue("$size", model.SizeBytes);
        cmd.Parameters.AddWithValue("$created", model.CreatedAt.ToString("O"));
        cmd.Parameters.AddWithValue("$status", model.Status.ToString());
        cmd.Parameters.AddWithValue("$metrics", JsonSerializer.Serialize(model.PerformanceMetrics, _jsonOptions));
        cmd.Parameters.AddWithValue("$params", JsonSerializer.Serialize(model.Hyperparameters, _jsonOptions));
        cmd.Parameters.AddWithValue("$azure", (object?)model.AzureMlModelId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$deployed", model.IsDeployed ? 1 : 0);
        cmd.Parameters.AddWithValue("$endpoint", (object?)model.DeploymentEndpoint ?? DBNull.Value);
        cmd.ExecuteNonQuery();
    }

    private MlModel MapModel(Microsoft.Data.Sqlite.SqliteDataReader reader)
    {
        var metricsJson = reader.IsDBNull(reader.GetOrdinal("performance_metrics")) ? "{}" : reader.GetString(reader.GetOrdinal("performance_metrics"));
        var paramsJson = reader.IsDBNull(reader.GetOrdinal("hyperparameters")) ? "{}" : reader.GetString(reader.GetOrdinal("hyperparameters"));

        return new MlModel
        {
            Id = Guid.Parse(reader.GetString(reader.GetOrdinal("id"))),
            Name = reader.GetString(reader.GetOrdinal("name")),
            Description = reader.IsDBNull(reader.GetOrdinal("description")) ? null : reader.GetString(reader.GetOrdinal("description")),
            ExperimentId = Guid.Parse(reader.GetString(reader.GetOrdinal("experiment_id"))),
            Algorithm = reader.GetString(reader.GetOrdinal("algorithm")),
            Framework = reader.GetString(reader.GetOrdinal("framework")),
            Version = reader.GetInt32(reader.GetOrdinal("version")),
            FilePath = reader.GetString(reader.GetOrdinal("file_path")),
            SizeBytes = reader.GetInt64(reader.GetOrdinal("size_bytes")),
            CreatedAt = DateTime.Parse(reader.GetString(reader.GetOrdinal("created_at"))),
            Status = Enum.Parse<ModelStatus>(reader.GetString(reader.GetOrdinal("status"))),
            PerformanceMetrics = JsonSerializer.Deserialize<Dictionary<string, double>>(metricsJson, _jsonOptions)?.AsReadOnly() ?? new Dictionary<string, double>().AsReadOnly(),
            Hyperparameters = JsonSerializer.Deserialize<Dictionary<string, object>>(paramsJson, _jsonOptions)?.AsReadOnly() ?? new Dictionary<string, object>().AsReadOnly(),
            AzureMlModelId = reader.IsDBNull(reader.GetOrdinal("azure_ml_model_id")) ? null : reader.GetString(reader.GetOrdinal("azure_ml_model_id")),
            IsDeployed = reader.GetInt32(reader.GetOrdinal("is_deployed")) == 1,
            DeploymentEndpoint = reader.IsDBNull(reader.GetOrdinal("deployment_endpoint")) ? null : reader.GetString(reader.GetOrdinal("deployment_endpoint"))
        };
    }
}
