using System.Collections.Concurrent;
using System.Globalization;
using AimranDataScienceLab.Gateway;
using AIMRAN_Data_Science_Lab.Models;

namespace AIMRAN_Data_Science_Lab.Services.MachineLearning;

/// <summary>Trains models in the Python engine and records every attempt as a run of an experiment.</summary>
public interface IModelTraining
{
    Task<ModelTrainingResult> TrainAsync(ModelTrainingRequest request, CancellationToken cancellationToken = default);

    /// <summary>Stops the training of an experiment. False when this app isn't training it.</summary>
    bool Stop(Guid experimentId);
}

public sealed record ModelTrainingRequest
{
    /// <summary>Not needed with an experiment, which is trained on its own dataset.</summary>
    public Guid? DatasetId { get; init; }
    public required string TargetColumn { get; init; }
    /// <summary>An <see cref="TrainingAlgorithm.Id"/>.</summary>
    public required string Algorithm { get; init; }
    public IReadOnlyDictionary<string, object> Settings { get; init; } = new Dictionary<string, object>();
    /// <summary>The share of rows kept back to score the model.</summary>
    public double TestShare { get; init; } = 0.2;
    public uint Seed { get; init; } = 42;
    public Guid? ExperimentId { get; init; }
    public Guid? ProjectId { get; init; }
    public string? ExperimentName { get; init; }
    public string? ModelName { get; init; }
}

public sealed record ModelTrainingResult(
    MlModel Model, Experiment Experiment, ExperimentRun Run, IReadOnlyList<string> Features, int TrainRows, int TestRows);

/// <summary>An algorithm the Python engine can train (modeling.py), with the settings a person may want to change.</summary>
public sealed record TrainingAlgorithm(string Id, string Name, IReadOnlyList<TrainingSetting> Settings)
{
    private static readonly TrainingSetting
        Trees = new("n_estimators", "Number of trees", 1, 500, true, "100"),
        Depth = new("max_depth", "Deepest level", 1, 128, true, "no limit"),
        Leaf = new("min_samples_leaf", "Fewest rows in a leaf", 1, 100000, true, "1"),
        Split = new("min_samples_split", "Fewest rows to split", 2, 100000, true, "2");

    public static readonly IReadOnlyList<TrainingAlgorithm> All =
    [
        new("random_forest", "Random forest", [Trees, Depth, Leaf, Split]),
        new("decision_tree", "Decision tree", [Depth, Leaf, Split]),
        new("logistic_regression", "Logistic regression",
            [new("C", "Fit strength (C)", 1e-10, 1e8, false, "1"), new("max_iter", "Most iterations", 1, 10000, true, "1000")]),
        new("linear_regression", "Linear regression", []),
        new("ridge", "Ridge regression", [new("alpha", "Smoothing (alpha)", 0, 1e8, false, "1")])
    ];
}

public sealed record TrainingSetting(string Name, string Label, double Min, double Max, bool Whole, string Default);

public sealed class ModelTraining(
    IDatasetService datasets, IProjectService projects, IExperimentService experiments, IModelService models,
    IPythonEngineClient engine, LabWorkspace workspace) : IModelTraining
{
    private const string DefaultProject = "My Lab";
    private readonly ConcurrentDictionary<Guid, CancellationTokenSource> _running = new();
    private readonly SemaphoreSlim _preparing = new(1);

    public bool Stop(Guid experimentId)
    {
        if (!_running.TryGetValue(experimentId, out var training)) return false;
        try { training.Cancel(); }
        catch (ObjectDisposedException) { return false; }
        return true;
    }

    public async Task<ModelTrainingResult> TrainAsync(ModelTrainingRequest request, CancellationToken cancellationToken = default)
    {
        var algorithm = TrainingAlgorithm.All.FirstOrDefault(a => a.Id == request.Algorithm)
            ?? throw new ArgumentException($"The lab can't train '{request.Algorithm}'. Choose one of: {string.Join(", ", TrainingAlgorithm.All.Select(a => a.Id))}.");
        if (!(request.TestShare is > 0 and < 1))
            throw new ArgumentException("The share of rows kept for testing must be between 0 and 1.");

        var experiment = request.ExperimentId is { } known
            ? await experiments.GetByIdAsync(known, cancellationToken) ?? throw new InvalidOperationException("That experiment is no longer in the lab.")
            : null;
        var datasetId = experiment?.DatasetId ?? request.DatasetId ?? throw new ArgumentException("Choose a dataset to train on.");
        var dataset = await datasets.GetByIdAsync(datasetId, cancellationToken)
            ?? throw new InvalidOperationException("That dataset is no longer in the lab.");
        var path = workspace.FileOf(dataset);
        var columns = (await datasets.GetPreviewAsync(datasetId, 1, cancellationToken)).Columns;
        if (!columns.Contains(request.TargetColumn))
            throw new ArgumentException($"{dataset.Name} has no column called '{request.TargetColumn}'. Its columns are: {string.Join(", ", columns)}.");

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        await _preparing.WaitAsync(cancellationToken);
        try
        {
            experiment ??= await ExperimentAsync(request, dataset, cancellationToken);
            if (!_running.TryAdd(experiment.Id, stop))
                throw new InvalidOperationException($"{experiment.Name} is already being trained. Wait for it to finish or stop it.");
        }
        finally { _preparing.Release(); }

        try
        {
            return await RunAsync(request, algorithm, experiment, path, stop.Token);
        }
        finally { _running.TryRemove(experiment.Id, out _); }
    }

    private async Task<ModelTrainingResult> RunAsync(
        ModelTrainingRequest request, TrainingAlgorithm algorithm, Experiment experiment, string path, CancellationToken stop)
    {
        var settings = string.Join(", ", request.Settings.Select(s => string.Create(CultureInfo.InvariantCulture, $"{s.Key}={s.Value}")));
        var log = $"{algorithm.Name}{(settings == "" ? "" : $" ({settings})")} to predict {request.TargetColumn}.";
        var run = new ExperimentRun { StartedAt = DateTime.UtcNow, LogOutput = log };
        try
        {
            await experiments.StartAsync(
                experiment.Id,
                new Dictionary<string, object>(request.Settings) { ["algorithm"] = algorithm.Id, ["target_column"] = request.TargetColumn },
                cancellationToken: stop);
            var trained = await engine.TrainModelAsync(new TrainModelRequest
            {
                DatasetPath = path,
                Algorithm = algorithm.Id,
                Framework = "scikit-learn",
                Hyperparameters = request.Settings,
                TargetColumn = request.TargetColumn,
                RandomState = request.Seed,
                TrainTestSplit = Math.Round(1 - request.TestShare, 6)
            }, stop);
            stop.ThrowIfCancellationRequested();

            var features = trained.FeatureColumns ?? [];
            var model = await models.RegisterAsync(new MlModel
            {
                Name = string.IsNullOrWhiteSpace(request.ModelName) ? $"{experiment.Name} ({algorithm.Name})" : request.ModelName.Trim(),
                Description = $"Predicts {request.TargetColumn} ({trained.Task}) from {string.Join(", ", features)}.",
                ExperimentId = experiment.Id,
                Algorithm = algorithm.Id,
                Framework = "scikit-learn",
                FilePath = trained.ModelPath,
                SizeBytes = trained.SizeBytes,
                Status = ModelStatus.Trained,
                PerformanceMetrics = trained.Metrics,
                Hyperparameters = request.Settings
            }, CancellationToken.None);
            run = await experiments.RecordRunAsync(experiment.Id, run with
            {
                Status = ExperimentStatus.Completed,
                CompletedAt = DateTime.UtcNow,
                Metrics = trained.Metrics,
                LogOutput = $"{log} Learned from {trained.TrainSampleCount:N0} rows and scored on {trained.TestSampleCount:N0}."
            }, CancellationToken.None);
            var finished = await experiments.GetByIdAsync(experiment.Id, CancellationToken.None) ?? experiment;
            return new ModelTrainingResult(model, finished, run, features, trained.TrainSampleCount, trained.TestSampleCount);
        }
        catch (Exception error)
        {
            // The engine finishes a fit it has started, but nothing it returns is kept.
            var stopped = stop.IsCancellationRequested;
            await experiments.RecordRunAsync(experiment.Id, run with
            {
                Status = stopped ? ExperimentStatus.Cancelled : ExperimentStatus.Failed,
                CompletedAt = DateTime.UtcNow,
                ErrorMessage = stopped ? "Stopped before it finished." : error.Message
            }, CancellationToken.None);
            throw;
        }
    }

    /// <summary>Repeated training with the same goal joins one experiment, so its runs can be compared.</summary>
    private async Task<Experiment> ExperimentAsync(ModelTrainingRequest request, Dataset dataset, CancellationToken ct)
    {
        var all = await projects.GetAllAsync(ct);
        Project project;
        if (request.ProjectId is { } id)
            project = all.FirstOrDefault(p => p.Id == id) ?? throw new InvalidOperationException("That project is no longer in the lab.");
        else
            project = all is [var only] ? only : all.FirstOrDefault(p => p.Name == DefaultProject)
                ?? await projects.CreateAsync(DefaultProject, workspace.Root, "Models trained without choosing a project.", ct);

        var name = string.IsNullOrWhiteSpace(request.ExperimentName) ? $"Predict {request.TargetColumn} from {dataset.Name}" : request.ExperimentName.Trim();
        return (await experiments.GetByProjectAsync(project.Id, ct)).FirstOrDefault(e => e.Name == name && e.DatasetId == dataset.Id)
            ?? await experiments.CreateAsync(name, project.Id, dataset.Id, cancellationToken: ct);
    }
}
