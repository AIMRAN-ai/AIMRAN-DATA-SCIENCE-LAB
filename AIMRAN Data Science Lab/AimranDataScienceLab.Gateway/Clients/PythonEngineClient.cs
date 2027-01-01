using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using AimranDataScienceLab.Gateway.Configuration;
using Microsoft.Extensions.Options;

namespace AimranDataScienceLab.Gateway.Clients;

/// <summary>
/// HTTP client that communicates with the Python FastAPI AI Engine.
/// </summary>
internal sealed class PythonEngineClient : IPythonEngineClient
{
    private readonly HttpClient _http;
    private readonly PythonEngineConfig _config;
    private readonly JsonSerializerOptions _jsonOptions;

    public PythonEngineClient(HttpClient httpClient, IOptions<GatewayOptions> options)
    {
        _http = httpClient;
        _config = options.Value.PythonEngine;
        _jsonOptions = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
            PropertyNameCaseInsensitive = true
        };
    }

    #region Health

    public async Task<EngineHealthStatus> CheckHealthAsync(CancellationToken cancellationToken = default)
    {
        var sw = Stopwatch.StartNew();
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(_config.Timeout);
        try
        {
            using var response = await _http.GetAsync(_config.HealthEndpoint, limit.Token);
            sw.Stop();

            return new EngineHealthStatus
            {
                EngineName = "Python AI Engine",
                IsHealthy = response.IsSuccessStatusCode,
                Managed = await EngineHealth.IsManagedAsync(response, limit.Token),
                ResponseTime = sw.Elapsed,
                Version = response.Headers.TryGetValues("X-Engine-Version", out var values) ? values.FirstOrDefault() : null
            };
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            sw.Stop();
            return new EngineHealthStatus
            {
                EngineName = "Python AI Engine",
                IsHealthy = false,
                ResponseTime = sw.Elapsed,
                ErrorMessage = ex.Message
            };
        }
    }

    #endregion

    #region Experiment Operations

    public async Task<PythonExperimentResult> SubmitExperimentAsync(
        SubmitExperimentRequest request,
        CancellationToken cancellationToken = default)
    {
        var payload = new
        {
            experiment_id = request.ExperimentId.ToString(),
            name = request.Name,
            dataset_path = request.DatasetPath,
            hyperparameters = request.Hyperparameters,
            compute_target = request.ComputeTarget
        };

        return await PostAsync<PythonExperimentResult>("/api/experiments/submit", payload, cancellationToken);
    }

    public async Task<PythonExperimentStatus> GetExperimentStatusAsync(
        string experimentRunId,
        CancellationToken cancellationToken = default)
    {
        return await SendAsync<PythonExperimentStatus>(ct => _http.GetAsync($"/api/experiments/{experimentRunId}/status", ct), _config.Timeout, cancellationToken);
    }

    public async Task CancelExperimentAsync(string experimentRunId, CancellationToken cancellationToken = default)
    {
        await SendAsync<JsonElement>(ct => _http.PostAsync($"/api/experiments/{experimentRunId}/cancel", null, ct), _config.Timeout, cancellationToken);
    }

    public async IAsyncEnumerable<ExperimentMetricUpdate> StreamMetricsAsync(
        string experimentRunId,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        using var response = await _http.GetAsync(
            $"/api/experiments/{experimentRunId}/metrics/stream",
            HttpCompletionOption.ResponseHeadersRead,
            cancellationToken);
        response.EnsureSuccessStatusCode();

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        await foreach (var update in JsonSerializer.DeserializeAsyncEnumerable<ExperimentMetricUpdate>(
            stream, _jsonOptions, cancellationToken))
        {
            if (update is not null)
            {
                yield return update;
            }
        }
    }

    #endregion

    #region Model Operations

    public async Task<PythonTrainResult> TrainModelAsync(
        TrainModelRequest request,
        CancellationToken cancellationToken = default)
    {
        return await PostAsync<PythonTrainResult>("/api/models/train", request, cancellationToken, slow: true);
    }

    public async Task<PythonEvalResult> EvaluateModelAsync(
        string modelPath,
        string testDatasetPath,
        CancellationToken cancellationToken = default)
    {
        var payload = new { model_path = modelPath, test_dataset_path = testDatasetPath };
        return await PostAsync<PythonEvalResult>("/api/models/evaluate", payload, cancellationToken, slow: true);
    }

    public async Task<PythonPredictionResult> PredictAsync(
        string modelPath,
        IReadOnlyList<IReadOnlyDictionary<string, object>> inputData,
        CancellationToken cancellationToken = default)
    {
        var payload = new { model_path = modelPath, input_data = inputData };
        return await PostAsync<PythonPredictionResult>("/api/models/predict", payload, cancellationToken);
    }

    #endregion

    #region Data Profiling

    public Task<PythonTablePreview> PreviewTableAsync(
        string datasetPath,
        int rows,
        CancellationToken cancellationToken = default) =>
        PostAsync<PythonTablePreview>("/api/tables/preview", new { dataset_path = datasetPath, rows }, cancellationToken);

    public async Task<PythonProfileResult> ProfileDatasetAsync(
        string datasetPath,
        CancellationToken cancellationToken = default)
    {
        var payload = new { dataset_path = datasetPath };
        return await PostAsync<PythonProfileResult>("/api/profiling/profile", payload, cancellationToken);
    }

    public async Task<PythonOutlierResult> DetectOutliersAsync(
        string datasetPath,
        string method,
        IReadOnlyDictionary<string, object>? parameters = null,
        CancellationToken cancellationToken = default)
    {
        var payload = new { dataset_path = datasetPath, method, parameters };
        return await PostAsync<PythonOutlierResult>("/api/profiling/outliers", payload, cancellationToken);
    }

    #endregion

    #region Cleaning Intelligence

    public Task<PythonCleaningResult> CleanTableAsync(
        string datasetPath,
        string outputPath,
        IReadOnlyList<PythonCleaningStep> steps,
        CancellationToken cancellationToken = default) =>
        PostAsync<PythonCleaningResult>(
            "/api/cleaning/apply", new { dataset_path = datasetPath, output_path = outputPath, steps }, cancellationToken, slow: true);

    public async Task<PythonCleaningRecommendation> GetCleaningRecommendationsAsync(
        string datasetPath,
        object? existingProfile = null,
        CancellationToken cancellationToken = default)
    {
        var payload = new { dataset_path = datasetPath, existing_profile = existingProfile };
        return await PostAsync<PythonCleaningRecommendation>("/api/cleaning/recommend", payload, cancellationToken);
    }

    #endregion

    #region Code Execution

    public async Task<PythonCodeExecutionResult> ExecuteCodeAsync(
        string code,
        int timeoutSeconds = 30,
        string? workingDirectory = null,
        CancellationToken cancellationToken = default)
    {
        var payload = new { code, timeout_seconds = timeoutSeconds, working_directory = workingDirectory };
        return await PostAsync<PythonCodeExecutionResult>("/api/code/execute", payload, cancellationToken, slow: true);
    }

    #endregion

    #region Package Management

    public async Task<PythonPackageListResult> ListPackagesAsync(CancellationToken cancellationToken = default)
    {
        return await SendAsync<PythonPackageListResult>(ct => _http.GetAsync("/api/code/packages", ct), _config.Timeout, cancellationToken);
    }

    public async Task<PythonPackageActionResult> InstallPackageAsync(
        string packageName,
        string? version = null,
        CancellationToken cancellationToken = default)
    {
        var payload = new { package_name = packageName, version };
        return await PostAsync<PythonPackageActionResult>("/api/code/packages/install", payload, cancellationToken, slow: true);
    }

    public async Task<PythonPackageActionResult> UninstallPackageAsync(
        string packageName,
        CancellationToken cancellationToken = default)
    {
        var payload = new { package_name = packageName };
        return await PostAsync<PythonPackageActionResult>("/api/code/packages/uninstall", payload, cancellationToken, slow: true);
    }

    #endregion

    #region Visualization

    public async Task<PythonVisualizationResult> GenerateChartAsync(
        PythonVisualizationRequest request,
        CancellationToken cancellationToken = default)
    {
        return await PostAsync<PythonVisualizationResult>("/api/visualization/generate", request, cancellationToken);
    }

    #endregion

    #region Requests

    private Task<T> PostAsync<T>(string path, object payload, CancellationToken cancellationToken, bool slow = false) =>
        SendAsync<T>(ct => _http.PostAsJsonAsync(path, payload, _jsonOptions, ct), slow ? _config.LongTimeout : _config.Timeout, cancellationToken);

    /// <summary>Every request ends in a result or in a sentence that says what went wrong.</summary>
    private async Task<T> SendAsync<T>(
        Func<CancellationToken, Task<HttpResponseMessage>> send, TimeSpan limit, CancellationToken cancellationToken)
    {
        using var timer = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timer.CancelAfter(limit);
        try
        {
            using var response = await send(timer.Token);
            if (!response.IsSuccessStatusCode) throw await ReadErrorAsync(response, timer.Token);
            return await response.Content.ReadFromJsonAsync<T>(_jsonOptions, timer.Token)
                ?? throw new EngineRequestException("The Python engine sent an empty answer. Its log is on the Runtimes page.");
        }
        catch (OperationCanceledException error) when (!cancellationToken.IsCancellationRequested)
        {
            throw new EngineRequestException(
                $"The Python engine took too long, so the lab stopped waiting after {limit.TotalSeconds:0} seconds.", null, error);
        }
        catch (HttpRequestException error) when (error is not EngineRequestException)
        {
            throw new EngineRequestException(
                "The Python engine isn't running or can't be reached. Start it on the Runtimes page, then try again.", null, error);
        }
        catch (JsonException error)
        {
            throw new EngineRequestException(
                "The lab didn't understand the Python engine's answer. Another program may be using its port.", null, error);
        }
    }

    private static async Task<EngineRequestException> ReadErrorAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        string? detail = null;
        try
        {
            using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
            if (body.RootElement.ValueKind == JsonValueKind.Object && body.RootElement.TryGetProperty("detail", out var found))
                detail = found.ValueKind switch
                {
                    JsonValueKind.String => found.GetString(),
                    JsonValueKind.Array => string.Join(' ', found.EnumerateArray().Select(Field)),
                    _ => found.GetRawText()
                };
        }
        catch (JsonException)
        {
            // Not from the engine's own code. The status below still says that it failed.
        }

        if (response.StatusCode == HttpStatusCode.Forbidden && detail?.Contains("AIMRAN_DATA_DIR") == true)
            detail = "The Python engine was started with a different data folder, so it can't open this file. " +
                     "Stop it and start it again on the Runtimes page.";
        return new EngineRequestException(
            string.IsNullOrWhiteSpace(detail)
                ? $"The Python engine answered with an error ({(int)response.StatusCode}). Its log is on the Runtimes page."
                : detail,
            response.StatusCode);

        // {"loc": ["body", "task"], "msg": "Field required"} reads as "task: Field required".
        static string Field(JsonElement error)
        {
            if (error.ValueKind != JsonValueKind.Object || !error.TryGetProperty("msg", out var message)) return error.GetRawText();
            var where = error.TryGetProperty("loc", out var loc) && loc.ValueKind == JsonValueKind.Array
                ? string.Join('.', loc.EnumerateArray().Skip(1))
                : "";
            return where.Length > 0 ? $"{where}: {message}" : message.ToString();
        }
    }

    #endregion
}
