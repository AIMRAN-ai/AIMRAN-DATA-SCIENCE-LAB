using System.Net;
using System.Text.RegularExpressions;
using AIMRAN_Data_Science_Lab.Models;
using AIMRAN_Data_Science_Lab.Services;
using AIMRAN_Data_Science_Lab.Services.MachineLearning;
using AimranDataScienceLab.Gateway;

namespace AimranDataScienceLab.Shared.Tests;

public sealed class TrainingTests : IDisposable
{
    private const string Train = "/api/models/train", Evaluate = "/api/models/evaluate", File = "0123456789abcdef0123456789abcdef.skops";
    private readonly TestLab _lab = new();
    public void Dispose() => _lab.Dispose();

    private IModelTraining Training => _lab.Get<IModelTraining>();
    private IExperimentService Experiments => _lab.Get<IExperimentService>();
    private IModelService Models => _lab.Get<IModelService>();

    private void EngineTrains(double accuracy = 0.9) => _lab.Engine.On(Train, _ => new
    {
        model_path = File, metrics = new { accuracy, f1_score = 0.8 }, training_duration_seconds = 1.5, task = "classification",
        target_column = "bought", feature_columns = new[] { "age", "city" }, train_sample_count = 75, test_sample_count = 25, size_bytes = 2048
    });

    private async Task<ModelTrainingRequest> VisitsAsync() => new()
    {
        DatasetId = (await _lab.ImportAsync("visits", "age,city,bought\n31,Pune,yes\n45,Goa,no\n")).Id,
        TargetColumn = "bought",
        Algorithm = "random_forest"
    };

    [Fact]
    public async Task Training_registers_the_model_with_its_metrics()
    {
        EngineTrains();
        var request = await VisitsAsync() with { Settings = new Dictionary<string, object> { ["max_depth"] = 3 }, TestShare = 0.25, Seed = 7 };

        var result = await Training.TrainAsync(request);

        var sent = _lab.Engine.Requests.Single().Body;
        Assert.Equal(_lab.Workspace.Resolve("datasets/visits.csv"), sent.GetProperty("dataset_path").GetString());
        Assert.Equal(("random_forest", "scikit-learn", "bought", 0.75, 7), (
            sent.GetProperty("algorithm").GetString(), sent.GetProperty("framework").GetString(), sent.GetProperty("target_column").GetString(),
            sent.GetProperty("train_test_split").GetDouble(), sent.GetProperty("random_state").GetInt32()));
        Assert.Equal("""{"max_depth":3}""", sent.GetProperty("hyperparameters").GetRawText());

        var model = Assert.Single(await Models.GetAllAsync());
        Assert.Equal(result.Model.Id, model.Id);
        Assert.Equal(("Predict bought from visits (Random forest)", 1, ModelStatus.Trained, File, 2048L),
            (model.Name, model.Version, model.Status, model.FilePath, model.SizeBytes));
        Assert.Equal(0.9, model.PerformanceMetrics["accuracy"]);
        Assert.Equal("3", model.Hyperparameters["max_depth"].ToString());
        Assert.Equal("Predicts bought (classification) from age, city.", model.Description);

        var experiment = Assert.Single(await Experiments.GetAllAsync());
        Assert.Equal((ExperimentStatus.Completed, request.DatasetId, 0.9), (experiment.Status, experiment.DatasetId, experiment.Metrics["accuracy"]));
        var run = Assert.Single(experiment.Runs);
        Assert.Equal((1, ExperimentStatus.Completed, 0.9), (run.RunNumber, run.Status, run.Metrics["accuracy"]));
        Assert.Contains("max_depth=3", run.LogOutput);
        Assert.Contains("75 rows", run.LogOutput);
    }

    [Fact]
    public async Task Training_again_adds_a_run_and_a_version()
    {
        var request = await VisitsAsync();
        EngineTrains(0.7);
        await Training.TrainAsync(request);
        EngineTrains(0.8);
        var second = await Training.TrainAsync(request);

        Assert.Equal((2, 2), (second.Run.RunNumber, second.Model.Version));
        Assert.Equal([0.7, 0.8], Assert.Single(await Experiments.GetAllAsync()).Runs.Select(r => r.Metrics["accuracy"]));
        Assert.Single(await _lab.Get<IProjectService>().GetAllAsync());
    }

    [Fact]
    public async Task Failed_training_is_recorded_as_failed()
    {
        _lab.Engine.Fail(Train, HttpStatusCode.UnprocessableEntity, "Remove rows with missing labels before training.");
        await Assert.ThrowsAsync<EngineRequestException>(async () => await Training.TrainAsync(await VisitsAsync()));

        var experiment = Assert.Single(await Experiments.GetAllAsync());
        Assert.Equal(ExperimentStatus.Failed, experiment.Status);
        Assert.Contains("missing labels", Assert.Single(experiment.Runs).ErrorMessage);
        Assert.Empty(await Models.GetAllAsync());
    }

    [Fact]
    public async Task Stopped_training_is_recorded_and_keeps_no_model()
    {
        EngineTrains();
        _lab.Engine.Delay = TimeSpan.FromSeconds(30);
        var training = Training.TrainAsync(await VisitsAsync());
        Experiment experiment;
        while ((experiment = (await Experiments.GetAllAsync()).FirstOrDefault()!) is not { Status: ExperimentStatus.Running }) await Task.Delay(5);

        Assert.True(Training.Stop(experiment.Id));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => training);

        experiment = (await Experiments.GetByIdAsync(experiment.Id))!;
        Assert.Equal((ExperimentStatus.Cancelled, ExperimentStatus.Cancelled), (experiment.Status, Assert.Single(experiment.Runs).Status));
        Assert.Empty(await Models.GetAllAsync());
        Assert.False(Training.Stop(experiment.Id));
    }

    [Fact]
    public async Task An_experiment_is_trained_on_its_own_dataset()
    {
        EngineTrains();
        var request = await VisitsAsync();
        var project = await _lab.Get<IProjectService>().CreateAsync("Shop", _lab.Workspace.Root);
        var experiment = await Experiments.CreateAsync("Who buys", project.Id, request.DatasetId!.Value);

        var result = await Training.TrainAsync(request with { DatasetId = null, ExperimentId = experiment.Id });

        Assert.Equal((experiment.Id, project.Id), (result.Experiment.Id, result.Experiment.ProjectId));
        Assert.Equal(request.DatasetId, result.Experiment.DatasetId);
        Assert.Equal("Who buys (Random forest)", result.Model.Name);
    }

    [Theory]
    [InlineData("town", "random_forest", 0.2, "town")]
    [InlineData("bought", "xgboost", 0.2, "random_forest")]
    [InlineData("bought", "random_forest", 1.0, "between")]
    public async Task A_request_that_cannot_work_is_refused_before_anything_is_recorded(string target, string algorithm, double share, string words)
    {
        var request = await VisitsAsync() with { TargetColumn = target, Algorithm = algorithm, TestShare = share };
        var error = await Assert.ThrowsAsync<ArgumentException>(() => Training.TrainAsync(request));
        Assert.Contains(words, error.Message);
        Assert.Empty(await Experiments.GetAllAsync());
        Assert.Empty(_lab.Engine.Requests);
    }

    [Fact]
    public async Task Test_returns_engine_metrics_or_throws()
    {
        EngineTrains();
        var request = await VisitsAsync();
        var model = (await Training.TrainAsync(request)).Model;
        _lab.Engine.On(Evaluate, body => new { metrics = new { accuracy = 0.6 }, test_sample_count = body.GetProperty("model_path").GetString() == File ? 5 : 0 });

        var result = await Models.TestAsync(model.Id, request.DatasetId!.Value);
        Assert.Equal((0.6, 5), (result.Metrics["accuracy"], result.Rows));

        _lab.Engine.Fail(Evaluate, HttpStatusCode.Conflict, "Incompatible or damaged model. Retrain it.");
        Assert.Contains("Retrain", (await Assert.ThrowsAsync<EngineRequestException>(() => Models.TestAsync(model.Id, request.DatasetId.Value))).Message);
    }

    [Fact]
    public async Task Scores_on_rows_the_model_learned_from_come_with_a_warning()
    {
        EngineTrains();
        _lab.Engine.On(Evaluate, _ => new { metrics = new { accuracy = 0.99 }, test_sample_count = 100 });
        var request = await VisitsAsync();
        var model = (await Training.TrainAsync(request)).Model;
        async Task<string?> WarningAsync(Guid dataset) => (await Models.TestAsync(model.Id, dataset)).Warning;

        const string Honest = "Go by the scores on unseen rows, which were kept back in training.";
        Assert.Equal($"The model learned from rows in this data, so its scores on it are too good. {Honest}", await WarningAsync(request.DatasetId!.Value));
        var cleaned = await _lab.Get<IDatasetService>().CreateVersionAsync(request.DatasetId.Value, _lab.Workspace.Resolve("datasets/visits.csv"));
        Assert.Equal($"This is another version of the data that the model learned from, so its scores on it may be too good. {Honest}", await WarningAsync(cleaned.Id));
        Assert.Null(await WarningAsync((await _lab.ImportAsync("june", "age,city,bought\n50,Pune,no\n")).Id));
    }

    [Fact]
    public async Task A_model_file_from_elsewhere_cannot_be_tested()
    {
        EngineTrains();
        var request = await VisitsAsync();
        var trained = await Training.TrainAsync(request);
        var model = await Models.RegisterAsync("Mine", trained.Experiment.Id, "SVM", "PyTorch", "/models/mine.pt");
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => Models.TestAsync(model.Id, request.DatasetId!.Value));
        Assert.Contains("trained in the lab", error.Message);
    }

    [Fact]
    public async Task A_new_model_file_starts_without_the_old_scores()
    {
        EngineTrains();
        var trained = (await Training.TrainAsync(await VisitsAsync())).Model;
        await Models.DeployAsync(trained.Id, "shop");
        await Models.CreateVersionAsync(trained.Id, "/models/a.onnx");
        var third = await Models.CreateVersionAsync(trained.Id, "/models/b.onnx");
        Assert.Equal((3, 0, false), (third.Version, third.PerformanceMetrics.Count, third.IsDeployed));
    }

    [Fact]
    public async Task Status_can_be_changed()
    {
        EngineTrains();
        var model = (await Training.TrainAsync(await VisitsAsync())).Model;
        await Models.SetStatusAsync(model.Id, ModelStatus.Validated);
        Assert.Equal(ModelStatus.Validated, (await Models.GetByIdAsync(model.Id))!.Status);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Models.SetStatusAsync(Guid.NewGuid(), ModelStatus.Validated));
    }

    [Fact]
    public void The_engine_knows_every_algorithm_and_setting_the_lab_offers()
    {
        var folder = new DirectoryInfo(AppContext.BaseDirectory);
        while (!Directory.Exists(Path.Combine(folder!.FullName, "ai-engine"))) folder = folder.Parent;
        var engine = System.IO.File.ReadAllText(Path.Combine(folder.FullName, "ai-engine", "modeling.py"));
        foreach (var algorithm in TrainingAlgorithm.All)
        {
            Assert.Contains($"\"{algorithm.Id.Replace("_", "")}\"", engine);
            foreach (var setting in algorithm.Settings)
                Assert.Matches($"\"{setting.Name}\"\\]? ?[:=] \\({Regex.Escape(FormattableString.Invariant($"{setting.Min}, {setting.Max}"))}, {(setting.Whole ? "int" : "float")}\\)",
                    engine.Replace("1e8", "100000000").Replace("1e-10", "1E-10"));
        }
    }
}
