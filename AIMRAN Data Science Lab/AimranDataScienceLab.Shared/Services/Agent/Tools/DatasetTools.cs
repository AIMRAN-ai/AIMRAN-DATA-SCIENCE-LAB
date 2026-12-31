using System.Text.Json;
using AIMRAN_Data_Science_Lab.Models;
using AIMRAN_Data_Science_Lab.Models.Auth;
using AIMRAN_Data_Science_Lab.Models.DataCleaning;

namespace AIMRAN_Data_Science_Lab.Services.Agent;

internal static class DatasetTools
{
    internal static readonly ToolParameter Dataset = new("dataset", ToolType.Text,
        "The dataset's name, name and version (\"orders v2\"), or id. A name alone means its newest version.", Required: true);

    private static readonly string[] Steps = [.. Enum.GetValues<CleaningOperationType>().Select(o => JsonNamingPolicy.SnakeCaseLower.ConvertName(o.ToString()))];

    public static readonly LabTool[] All =
    [
        new("dataset_list", "List datasets", "Lists the lab's datasets with their versions and sizes.", [], AimranPermission.ViewDatasets, ToolRisk.Free,
            LabTools.Read("List the datasets", async (context, ct) =>
            {
                var workspace = context.Get<LabWorkspace>();
                return LabTools.Json((await context.Get<IDatasetService>().GetAllAsync(ct)).Select(d => new
                {
                    d.Id, d.Name, d.Version, Rows = d.RowCount, Columns = d.ColumnCount, d.Format, d.Description,
                    File = workspace.Contains(d.FilePath) ? workspace.Relative(d.FilePath) : d.FilePath
                }));
            })),

        new("dataset_preview", "Preview a dataset", "Returns the column names and first rows of a dataset.",
            [Dataset, new("rows", ToolType.Integer, "How many rows. 20 if left out.", Min: 1, Max: 200)], AimranPermission.ViewDatasets, ToolRisk.Free,
            async (context, _) =>
            {
                var dataset = await context.DatasetAsync();
                return new LabAction($"Look at the first rows of {Label(dataset)}", async (running, ct) =>
                {
                    var preview = await running.Get<IDatasetService>().GetPreviewAsync(dataset.Id, running.Arguments.Whole("rows") ?? 20, ct);
                    return LabTools.Json(new { preview.TotalRows, preview.Columns, preview.Rows });
                });
            }),

        new("dataset_profile", "Profile a dataset", "Measures a dataset: type, missing values, spread and common values of each column, problems, and suggested cleaning steps.",
            [Dataset], AimranPermission.ViewDatasets, ToolRisk.Free,
            async (context, _) =>
            {
                var dataset = await context.DatasetAsync();
                return new LabAction($"Measure {Label(dataset)}", async (running, ct) =>
                {
                    var profile = await running.Get<IDataProfilingService>().ProfileDatasetAsync(dataset.Id, cancellationToken: ct);
                    return LabTools.Json(new
                    {
                        profile.TotalRows, profile.RowsRead, profile.DuplicateRows, QualityScore = Math.Round(profile.QualityScore.OverallScore, 1),
                        Columns = profile.Columns.Select(c => new
                        {
                            c.Name, Type = c.DataType, Missing = c.MissingCount, Unique = c.UniqueCount, c.Min, c.Max, c.Mean, c.Median, c.StandardDeviation,
                            Outliers = c.OutlierCount, Common = c.TopValues.Take(5).Select(v => $"{v.Value} ({v.Count})"), Problems = c.Issues.Select(i => i.Description)
                        }),
                        SuggestedSteps = profile.Recommendations.Select(r => new { Operation = r.OperationType, Column = r.SuggestedParameters.GetValueOrDefault("column"), r.Description })
                    });
                });
            }),

        new("dataset_outliers", "Find outliers", "Finds unusual numbers in a dataset. It changes nothing.",
            [
                Dataset, new("method", ToolType.Text, "iqr if left out.", Choices: ["iqr", "zscore", "modified_zscore"]),
                new("columns", ToolType.List, "Only these columns.", Items: new("column", ToolType.Text, "A column name.")),
                new("threshold", ToolType.Number, "How far out counts: 1.5 is usual for iqr, 3 for zscore, 3.5 for modified_zscore.", Min: 0.1, Max: 100)
            ], AimranPermission.ViewDatasets, ToolRisk.Free,
            async (context, _) =>
            {
                var dataset = await context.DatasetAsync();
                return new LabAction($"Look for unusual numbers in {Label(dataset)}", async (running, ct) =>
                {
                    var method = running.Arguments.Text("method") switch
                    {
                        "zscore" => OutlierDetectionMethod.ZScore,
                        "modified_zscore" => OutlierDetectionMethod.ModifiedZScore,
                        _ => OutlierDetectionMethod.IQR
                    };
                    var options = new OutlierDetectionOptions { Threshold = running.Arguments.Number("threshold") };
                    var service = running.Get<IOutlierDetectionService>();
                    var result = running.Arguments.Texts("columns") is { Count: > 0 } columns
                        ? await service.DetectOutliersInColumnsAsync(dataset.Id, columns, method, options, ct)
                        : await service.DetectOutliersAsync(dataset.Id, method, options, ct);
                    return LabTools.Json(new
                    {
                        Found = result.TotalOutliersDetected, result.RowsRead, result.TotalRows,
                        Columns = result.ColumnResults.Where(c => c.OutlierCount > 0).Select(c => new
                        {
                            Column = c.ColumnName, Count = c.OutlierCount, Lower = c.Bounds?.LowerBound, Upper = c.Bounds?.UpperBound,
                            Examples = c.Outliers.Take(20).Select(o => new { Row = o.RowIndex, o.Value })
                        })
                    });
                });
            }),

        new("dataset_import", "Import a file", "Adds a CSV, TSV, JSON, Excel or Parquet file to the lab. A file outside the lab's folder is copied in, after the person approves.",
            [
                new("path", ToolType.Text, "A path in the lab's folder, such as sales.csv, or a full path elsewhere on this computer.", Required: true),
                new("name", ToolType.Text, "The dataset's name. Uses the file name if left out."), new("description", ToolType.Text, "What the data is.")
            ], AimranPermission.ImportDataset, ToolRisk.Undoable,
            (context, _) =>
            {
                var workspace = context.Get<LabWorkspace>();
                var given = context.Arguments.Text("path")!.Trim().Trim('"');
                // Windows signs in to a server just to see whether a file is there, before anyone has approved.
                if (given.StartsWith(@"\\") || given.StartsWith("//")) throw new InvalidOperationException("Network paths can't be imported. Copy the file to this computer first.");
                var outside = Path.IsPathFullyQualified(given) && !workspace.Contains(given);
                var path = outside ? Path.GetFullPath(given) : workspace.Resolve(given);
                if (!File.Exists(path))
                {
                    // Tools such as OpenCode have a working folder of their own, and their AI looks there first.
                    var name = Path.GetFileName(path);
                    throw new InvalidOperationException($"There is no file at {given}. " + (workspace.Contains(name) && File.Exists(workspace.Resolve(name))
                        ? $"The lab's folder has one with that name: use the path {name}."
                        : $"Paths start in the lab's folder, {workspace.Root}. Use file_list to see the files."));
                }
                return Task.FromResult(new LabAction(outside ? $"Copy {path} into the lab and import it" : $"Import {workspace.Relative(path)}", async (running, ct) =>
                {
                    var name = running.Arguments.Text("name") is { Length: > 0 } chosen ? chosen : Path.GetFileNameWithoutExtension(path);
                    var dataset = await running.Get<IDatasetService>().CreateAsync(name, path, running.Arguments.Text("description"), ct);
                    if (dataset.FilePath != path) running.Undo.Added(dataset.FilePath);
                    running.Undo.Created("dataset", dataset.Id);
                    return new LabToolResult($"Imported {Label(dataset)}: {dataset.RowCount:N0} rows, {dataset.ColumnCount} columns. Its id is {dataset.Id}.");
                }, Ask: outside));
            }),

        new("dataset_clean", "Clean a dataset",
            "Cleans a dataset and saves the result as its next version. The original stays as it is. Give steps, or leave them out to let the lab choose from the data.",
            [
                Dataset,
                new("steps", ToolType.List, "The steps, in order.", Items: new("step", ToolType.Object, "One cleaning step.", Fields:
                [
                    new("operation", ToolType.Text, "What to do.", Required: true, Choices: Steps),
                    new("columns", ToolType.List, "Only these columns. Every column that suits the step if left out.", Items: new("column", ToolType.Text, "A column name.")),
                    new("options", ToolType.Object, "impute_constant: value. replace_values: find, replace_with. remove_outliers, cap_outliers: threshold. " +
                        "drop_missing_rows, drop_missing_columns: threshold (0 to 1). normalize_case: style. parse_numbers: decimal. normalize_date_time: day_first (true or false, for dates like 03/04/2025 that fit both ways; as this computer writes them if left out). remove_duplicates: keep.")
                ])),
                new("level", ToolType.Text, "How much to change when no steps are given. balanced if left out.", Choices: ["conservative", "balanced", "aggressive"])
            ], AimranPermission.ImportDataset, ToolRisk.Undoable,
            async (context, _) =>
            {
                var dataset = await context.DatasetAsync();
                return new LabAction($"Clean {Label(dataset)} and save a new version", async (running, ct) =>
                {
                    var cleaning = running.Get<IDataCleaningService>();
                    var steps = running.Arguments.Element("steps") is { } given && given.GetArrayLength() > 0
                        ? [.. given.EnumerateArray().Select(Step)]
                        : await cleaning.PlanAsync(dataset.Id, Enum.Parse<CleaningAggressiveness>(running.Arguments.Text("level") ?? "balanced", ignoreCase: true), ct);
                    if (steps.Count == 0) return new LabToolResult("Nothing needed changing, so no new version was saved.");
                    var outcome = await cleaning.ApplyAsync(dataset.Id, steps, ct);
                    if (outcome.Changed)
                    {
                        running.Undo.Added(outcome.Result.FilePath);
                        running.Undo.Created("dataset", outcome.Result.Id);
                    }
                    return new LabToolResult(outcome.Summary + string.Concat(outcome.Steps.SelectMany(s => s.Details).Select(d => "\n- " + d)));
                });
            }),

        new("chart_create", "Draw a chart", "Draws a chart from a dataset, returns the picture with the numbers behind it, and saves it in the lab's charts folder.",
            [
                Dataset, new("type", ToolType.Text, "The kind of chart.", Required: true, Choices: ["bar", "line", "scatter", "histogram", "box", "heatmap", "correlation"]),
                new("x", ToolType.Text, "The column for the horizontal axis. Needed for bar, line, scatter and histogram."),
                new("y", ToolType.Text, "The column for the vertical axis. Needed for bar, line and scatter."),
                new("columns", ToolType.List, "Only these columns, for box, heatmap and correlation.", Items: new("column", ToolType.Text, "A column name.")),
                new("title", ToolType.Text, "The chart's title."),
                new("aggregate", ToolType.Text, "What a bar shows when its label repeats. mean if left out.", Choices: ["mean", "sum", "median", "min", "max", "count"]),
                new("bins", ToolType.Integer, "How many bars a histogram has.", Min: 1, Max: 200)
            ], AimranPermission.ViewDatasets, ToolRisk.Undoable,
            async (context, _) =>
            {
                var dataset = await context.DatasetAsync();
                return new LabAction($"Draw a {context.Arguments.Text("type")} chart of {Label(dataset)}", async (running, ct) =>
                {
                    var arguments = running.Arguments;
                    var workspace = running.Get<LabWorkspace>();
                    var options = new Dictionary<string, object>();
                    if (arguments.Text("aggregate") is { } aggregate) options["aggregate"] = aggregate;
                    if (arguments.Whole("bins") is { } bins) options["bins"] = bins;
                    var chart = await running.Get<IVisualizationService>().GenerateChartAsync(new VisualizationRequest
                    {
                        DatasetPath = workspace.FileOf(dataset), ChartType = arguments.Text("type")!, XColumn = arguments.Text("x"), YColumn = arguments.Text("y"),
                        Columns = arguments.Texts("columns"), Title = arguments.Text("title"), Options = options.Count > 0 ? options : null
                    }, ct);
                    var picture = Convert.FromBase64String(chart.FigureBase64);
                    var path = workspace.NewFile("charts", arguments.Text("title") ?? $"{dataset.Name} {arguments.Text("type")}", ".png");
                    running.Undo.BeforeChange(path);
                    await File.WriteAllBytesAsync(path, picture, ct);
                    return new LabToolResult($"Saved as {workspace.Relative(path)}.\n{chart.Summary}".TrimEnd(), Image: picture);
                });
            }),

        new("dataset_delete", "Delete a dataset", "Removes one version of a dataset from the lab. Its file stays. Refused while a trained model depends on it.",
            [Dataset], AimranPermission.DeleteDataset, ToolRisk.Ask,
            async (context, _) =>
            {
                var dataset = await context.DatasetAsync();
                var experiments = await UsersOf(context, dataset);
                return new LabAction($"Delete {Label(dataset)} from the lab" + (experiments == 0 ? "" : $", with {experiments} experiment(s) that use it") + ". This can't be undone.",
                    async (running, ct) =>
                    {
                        if (await UsersOf(running, dataset) != experiments) throw new InvalidOperationException($"Other work started to use {Label(dataset)} in the meantime, so it wasn't deleted.");
                        await running.Get<IDatasetService>().DeleteAsync(dataset.Id, ct);
                        return new LabToolResult($"Deleted {Label(dataset)}. Its file is still at {dataset.FilePath}.");
                    });
            })
    ];

    internal static string Label(Dataset dataset) => $"{dataset.Name} v{dataset.Version}";

    /// <summary>How many experiments would be deleted with the dataset. Refuses when that would take models along.</summary>
    private static async Task<int> UsersOf(LabToolContext context, Dataset dataset)
    {
        var experiments = (await context.Get<IExperimentService>().GetAllAsync()).Where(e => e.DatasetId == dataset.Id).ToList();
        await ModelTools.RefuseIfModelsDependAsync(context, experiments, Label(dataset));
        return experiments.Count;
    }

    private static CleaningStep Step(JsonElement step) => new(
        Enum.GetValues<CleaningOperationType>()[Array.IndexOf(Steps, step.GetProperty("operation").GetString())],
        step.TryGetProperty("columns", out var columns) && columns.ValueKind == JsonValueKind.Array ? [.. columns.EnumerateArray().Select(c => c.GetString()!)] : null,
        step.TryGetProperty("options", out var options) && options.ValueKind == JsonValueKind.Object ? options.EnumerateObject().ToDictionary(o => o.Name, o => (object?)o.Value) : null);
}
