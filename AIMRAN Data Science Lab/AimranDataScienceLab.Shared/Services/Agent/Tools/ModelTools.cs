using System.Text.Json;
using AIMRAN_Data_Science_Lab.Models;
using AIMRAN_Data_Science_Lab.Models.Auth;
using AIMRAN_Data_Science_Lab.Services.MachineLearning;
using AimranDataScienceLab.Gateway;

namespace AIMRAN_Data_Science_Lab.Services.Agent;

internal static class ModelTools
{
    private static readonly ToolParameter Model = new("model", ToolType.Text, "The model's name, name and version, or id. A name alone means its newest version.", Required: true);
    private static readonly ToolParameter Name = new("name", ToolType.Text, "The name.", Required: true);
    private static readonly ToolParameter Description = new("description", ToolType.Text, "What it is for.");

    public static readonly LabTool[] All =
    [
        new("project_list", "List projects", "Lists the lab's projects.", [], AimranPermission.ViewProjects, ToolRisk.Free,
            LabTools.Read("List the projects", async (context, ct) =>
                LabTools.Json((await context.Get<IProjectService>().GetAllAsync(ct)).Select(p => new { p.Id, p.Name, p.Description, p.Status })))),

        new("project_create", "Create a project", "Creates a project to group experiments in.", [Name, Description], AimranPermission.CreateProject, ToolRisk.Undoable,
            (context, _) => Task.FromResult(new LabAction($"Create the project {context.Arguments.Text("name")}", async (running, ct) =>
            {
                var project = await running.Get<IProjectService>().CreateAsync(running.Arguments.Text("name")!, running.Get<LabWorkspace>().Root, running.Arguments.Text("description"), ct);
                running.Undo.Created("project", project.Id);
                return new LabToolResult($"Created the project {project.Name}. Its id is {project.Id}.");
            }))),

        new("experiment_list", "List experiments", "Lists experiments with their status, latest scores and runs.",
            [new("project", ToolType.Text, "Only this project: its name or id.")], AimranPermission.ViewExperiments, ToolRisk.Free,
            LabTools.Read("List the experiments", async (context, ct) =>
            {
                var service = context.Get<IExperimentService>();
                var found = context.Arguments.Has("project") ? await service.GetByProjectAsync((await context.ProjectAsync()).Id, ct) : await service.GetAllAsync(ct);
                return LabTools.Json(found.Select(e => new
                {
                    e.Id, e.Name, e.Description, e.Status, e.ProjectId, e.DatasetId, e.Metrics,
                    Runs = e.Runs.Select(r => new { Number = r.RunNumber, r.Status, r.LogOutput, Error = r.ErrorMessage, r.Metrics })
                }));
            })),

        new("experiment_create", "Create an experiment", "Creates an empty experiment on a dataset. model_train makes one by itself, so this is only needed to name or plan it first.",
            [Name, DatasetTools.Dataset, new("project", ToolType.Text, "The project's name or id. Can be left out when there is only one."), Description],
            AimranPermission.RunExperiment, ToolRisk.Undoable,
            async (context, ct) =>
            {
                var dataset = await context.DatasetAsync();
                var project = context.Arguments.Has("project") ? await context.ProjectAsync()
                    : await context.Get<IProjectService>().GetAllAsync(ct) is [var only] ? only
                    : throw new InvalidOperationException("Name the project. Use project_list to see them, or project_create to make one.");
                return new LabAction($"Create the experiment {context.Arguments.Text("name")} in {project.Name}", async (running, token) =>
                {
                    var experiment = await running.Get<IExperimentService>().CreateAsync(running.Arguments.Text("name")!, project.Id, dataset.Id, running.Arguments.Text("description"), token);
                    running.Undo.Created("experiment", experiment.Id);
                    return new LabToolResult($"Created the experiment {experiment.Name}. Its id is {experiment.Id}.");
                });
            }),

        new("experiment_delete", "Delete an experiment", "Deletes an experiment and its runs. Refused while a trained model depends on it.",
            [new("experiment", ToolType.Text, "The experiment's name or id.", Required: true)], AimranPermission.RunExperiment, ToolRisk.Ask,
            async (context, _) =>
            {
                var experiment = await context.ExperimentAsync();
                await RefuseIfModelsDependAsync(context, [experiment], experiment.Name);
                return new LabAction($"Delete the experiment {experiment.Name} and its {experiment.Runs.Count} run(s). This can't be undone.", async (running, ct) =>
                {
                    await RefuseIfModelsDependAsync(running, [experiment], experiment.Name);
                    await running.Get<IExperimentService>().DeleteAsync(experiment.Id, ct);
                    return new LabToolResult($"Deleted the experiment {experiment.Name}.");
                });
            }),

        new("model_list", "List models", "Lists trained models with their scores and settings.", [], AimranPermission.ViewModels, ToolRisk.Free,
            LabTools.Read("List the models", async (context, ct) => LabTools.Json((await context.Get<IModelService>().GetAllAsync(ct)).Select(Describe)))),

        new("model_compare", "Compare models", "Sorts models by one score, best first. Scores can be compared fairly only when dataset and predicted column are the same.",
            [
                new("metric", ToolType.Text, "The score to sort by, such as accuracy, f1_score, r2 or rmse.", Required: true),
                new("models", ToolType.List, "Only these models. All of them if left out.", Items: new("model", ToolType.Text, "A model's name or id."))
            ], AimranPermission.ViewModels, ToolRisk.Free,
            LabTools.Read("Compare models", async (context, ct) =>
            {
                var metric = context.Arguments.Text("metric")!;
                var models = new List<MlModel>();
                if (context.Arguments.Texts("models") is { Count: > 0 } names)
                    foreach (var name in names) models.Add(await context.ModelAsync(name));
                else models.AddRange(await context.Get<IModelService>().GetAllAsync(ct));
                var scored = models.Where(m => m.PerformanceMetrics.ContainsKey(metric)).ToList();
                if (scored.Count == 0)
                    return LabToolResult.Error($"None of these models has the score \"{metric}\". They have: {string.Join(", ", models.SelectMany(m => m.PerformanceMetrics.Keys).Distinct())}.");
                var smallerIsBetter = metric.Contains("error") || metric.Contains("loss") || metric is "rmse" or "mae" or "mse" or "mape";
                var datasets = (await context.Get<IExperimentService>().GetAllAsync(ct)).ToDictionary(e => e.Id, e => e.DatasetId);
                return LabTools.Json(new
                {
                    SortedBy = metric, Best = smallerIsBetter ? "lowest" : "highest",
                    SameDataset = scored.Select(m => datasets.GetValueOrDefault(m.ExperimentId)).Distinct().Count() == 1,
                    Models = (smallerIsBetter ? scored.OrderBy(m => m.PerformanceMetrics[metric]) : scored.OrderByDescending(m => m.PerformanceMetrics[metric])).Select(Describe),
                    WithoutThisScore = models.Except(scored).Select(m => m.Name)
                });
            })),

        new("model_evaluate", "Test a model", "Scores a model on a dataset with the same columns. Use data it hasn't learned from.",
            [Model, DatasetTools.Dataset], AimranPermission.ViewModels, ToolRisk.Free,
            async (context, _) =>
            {
                var (model, dataset) = (await context.ModelAsync(), await context.DatasetAsync());
                return new LabAction($"Test {Label(model)} on {DatasetTools.Label(dataset)}", async (running, ct) =>
                {
                    var result = await running.Get<IModelService>().TestAsync(model.Id, dataset.Id, ct);
                    return LabTools.Json(new
                    {
                        Model = Label(model), Dataset = DatasetTools.Label(dataset), result.Rows, result.Warning,
                        ScoresOnUnseenRows = model.PerformanceMetrics, ScoresOnThisData = result.Metrics
                    });
                });
            }),

        new("model_predict", "Predict", "Uses a model on new rows and returns its predictions in the same order.",
            [
                Model, new("rows", ToolType.List, "Up to 200 rows. Each is an object with a value for every column the model learned from; null for a missing value.", Required: true,
                    Items: new("row", ToolType.Object, "Column names and values."))
            ], AimranPermission.ViewModels, ToolRisk.Free,
            async (context, _) =>
            {
                var model = await context.ModelAsync();
                var rows = context.Arguments.Element("rows")!.Value;
                if (rows.GetArrayLength() is < 1 or > 200) throw new InvalidOperationException("Give 1 to 200 rows.");
                return new LabAction($"Predict {rows.GetArrayLength()} row(s) with {Label(model)}", async (running, ct) =>
                {
                    var values = rows.EnumerateArray().Select(row => (IReadOnlyDictionary<string, object>)row.EnumerateObject().ToDictionary(v => v.Name, v => (object)v.Value)).ToList();
                    var result = await running.Get<IPythonEngineClient>().PredictAsync(model.FilePath, values, ct);
                    return LabTools.Json(new { Model = Label(model), result.Predictions, result.Classes, result.ClassProbabilities });
                });
            }),

        new("model_train", "Train a model", "Trains a model to predict one column from the others, scores it on rows kept back, and records the run. Takes from seconds to many minutes.",
            [
                DatasetTools.Dataset, new("target", ToolType.Text, "The column to predict.", Required: true),
                new("algorithm", ToolType.Text, "How to learn. logistic_regression is for categories; linear_regression and ridge are for numbers.", Required: true,
                    Choices: [.. TrainingAlgorithm.All.Select(a => a.Id)]),
                new("settings", ToolType.Object, "Numbers that tune the algorithm. " + string.Join(" ", TrainingAlgorithm.All.Select(a =>
                    $"{a.Id}: {(a.Settings.Count > 0 ? string.Join(", ", a.Settings.Select(s => s.Name)) : "none, so leave settings out")}."))),
                new("test_share", ToolType.Number, "The share of rows kept back for scoring. 0.2 if left out.", Min: 0.05, Max: 0.5),
                new("name", ToolType.Text, "The model's name. Training again with the same name adds a version."),
                new("project", ToolType.Text, "The project's name or id.")
            ], AimranPermission.TrainModel, ToolRisk.Ask,
            async (context, _) =>
            {
                var arguments = context.Arguments;
                var dataset = await context.DatasetAsync();
                var algorithm = TrainingAlgorithm.All.First(a => a.Id == arguments.Text("algorithm"));
                var request = new ModelTrainingRequest
                {
                    DatasetId = dataset.Id, TargetColumn = arguments.Text("target")!, Algorithm = algorithm.Id, Settings = Settings(algorithm, arguments.Element("settings")),
                    TestShare = arguments.Number("test_share") ?? 0.2, ModelName = arguments.Text("name"), ProjectId = arguments.Has("project") ? (await context.ProjectAsync()).Id : null
                };
                return new LabAction($"Train a {algorithm.Name.ToLowerInvariant()} on {DatasetTools.Label(dataset)} to predict {request.TargetColumn}", async (running, ct) =>
                {
                    var result = await running.Get<IModelTraining>().TrainAsync(request, ct);
                    return LabTools.Json(new { Model = Label(result.Model), result.Model.Id, Experiment = result.Experiment.Name, Run = result.Run.RunNumber, result.TrainRows, result.TestRows, result.Features, Scores = result.Model.PerformanceMetrics });
                });
            }),

        new("model_promote", "Mark a model", "Marks a model as validated (good to use) or archived (no longer used). It doesn't put the model online.",
            [Model, new("stage", ToolType.Text, "The new mark.", Required: true, Choices: ["validated", "archived"])], AimranPermission.ManageModels, ToolRisk.Ask,
            async (context, _) =>
            {
                var model = await context.ModelAsync();
                var stage = context.Arguments.Text("stage")!;
                return new LabAction($"Mark {Label(model)} as {stage}", async (running, ct) =>
                {
                    await running.Get<IModelService>().SetStatusAsync(model.Id, Enum.Parse<ModelStatus>(stage, ignoreCase: true), ct);
                    return new LabToolResult($"{Label(model)} is now marked as {stage}.");
                });
            }),

        new("model_delete", "Delete a model", "Not available to AI. The person can delete models on the Models page.", [Model], AimranPermission.ViewModels, ToolRisk.Blocked,
            (_, _) => throw new InvalidOperationException("AI can't delete models."))
    ];

    private static string Label(MlModel model) => $"{model.Name} v{model.Version}";

    private static object Describe(MlModel model) => new
    {
        model.Id, model.Name, model.Version, model.Description, model.Algorithm, model.Status, Scores = model.PerformanceMetrics, Settings = model.Hyperparameters, model.ExperimentId, model.CreatedAt
    };

    /// <summary>Deleting an experiment also deletes its models, which AI must never do.</summary>
    internal static async Task RefuseIfModelsDependAsync(LabToolContext context, IReadOnlyList<Experiment> experiments, string what)
    {
        var models = (await context.Get<IModelService>().GetAllAsync()).Where(m => experiments.Any(e => e.Id == m.ExperimentId)).Select(Label).ToList();
        if (models.Count > 0)
            throw new InvalidOperationException($"{what} can't be deleted by AI, because these models would be deleted with it: {string.Join(", ", models)}. The person can do it in the lab.");
    }

    private static Dictionary<string, object> Settings(TrainingAlgorithm algorithm, JsonElement? given)
    {
        var settings = new Dictionary<string, object>();
        if (given is not { } values) return settings;
        var known = algorithm.Settings.Select(s => new ToolParameter(s.Name, s.Whole ? ToolType.Integer : ToolType.Number, s.Label, Min: s.Min, Max: s.Max)).ToList();
        if (known.Count == 0 && values.EnumerateObject().Any()) throw new InvalidOperationException($"{algorithm.Id} has no settings. Leave settings out.");
        if (ToolParameter.Problem(known, values, "settings") is { } problem) throw new InvalidOperationException(problem);
        foreach (var value in values.EnumerateObject().Where(v => v.Value.ValueKind == JsonValueKind.Number))
            settings[value.Name] = algorithm.Settings.First(s => s.Name == value.Name).Whole ? (int)value.Value.GetDouble() : value.Value.GetDouble();
        return settings;
    }
}
