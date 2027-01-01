using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using AIMRAN_Data_Science_Lab.Models.DataCleaning;
using AIMRAN_Data_Science_Lab.Services;
using AimranDataScienceLab.Engine.Data;
using AimranDataScienceLab.Gateway;

namespace AimranDataScienceLab.Shared.Tests;

public sealed class CleaningTests : IDisposable
{
    private const string Apply = "/api/cleaning/apply";
    private readonly TestLab _lab = new();
    public void Dispose() => _lab.Dispose();

    private IDataCleaningService Cleaning => _lab.Get<IDataCleaningService>();
    private string[] Files => [.. Directory.EnumerateFiles(_lab.Workspace.Root, "*", SearchOption.AllDirectories).Order()];

    [Fact]
    public async Task Cleaning_creates_the_next_version()
    {
        _lab.Engine.On(Apply, body =>
        {
            File.WriteAllText(body.GetProperty("output_path").GetString()!, "city,n\nPune,1\n");
            return new
            {
                changed = true, rows_before = 2, rows_after = 1, columns_before = 2, columns_after = 2,
                steps = new[] { new { operation = "remove_duplicates", rows_removed = 1, columns_removed = Array.Empty<string>(), cells_changed = 0, details = Array.Empty<string>() } }
            };
        });
        var sales = await _lab.ImportAsync("sales", "city,n\nPune,1\nPune,1\n");

        var outcome = await Cleaning.ApplyAsync(sales.Id,
            [new(CleaningOperationType.RemoveDuplicates, ["city"], new Dictionary<string, object?> { ["keep"] = "last" })]);

        Assert.True(outcome.Changed);
        Assert.Equal(("sales", 2, 1), (outcome.Result.Name, outcome.Result.Version, outcome.Result.RowCount));
        Assert.Equal((2, 1), (outcome.RowsBefore, outcome.RowsAfter));
        Assert.Equal("Saved as sales v2: 1 row removed.", outcome.Summary);
        Assert.Equal("city,n\nPune,1\nPune,1\n", File.ReadAllText(sales.FilePath));
        Assert.Equal("""[{"operation":"remove_duplicates","columns":["city"],"options":{"keep":"last"}}]""",
            _lab.Engine.Requests.Single().Body.GetProperty("steps").GetRawText());
    }

    [Theory]
    [InlineData("en-IN", true)]
    [InlineData("en-US", false)]
    public async Task Unclear_dates_are_read_as_this_computer_writes_them_unless_the_step_says_otherwise(string region, bool dayFirst)
    {
        System.Globalization.CultureInfo.CurrentCulture = new(region);
        _lab.Engine.On(Apply, _ => new { changed = false, rows_before = 1, rows_after = 1, columns_before = 2, columns_after = 2, steps = Array.Empty<object>() });
        var sales = await _lab.ImportAsync("sales", "day,n\n03/04/2025,1\n");

        await Cleaning.ApplyAsync(sales.Id,
        [
            new(CleaningOperationType.NormalizeDateTime),
            new(CleaningOperationType.NormalizeDateTime, Options: new Dictionary<string, object?> { ["day_first"] = !dayFirst }),
            new(CleaningOperationType.TrimWhitespace)
        ]);

        var options = _lab.Engine.Requests.Single().Body.GetProperty("steps").EnumerateArray().Select(s => s.GetProperty("options").GetRawText());
        Assert.Equal([$$"""{"day_first":{{(dayFirst ? "true" : "false")}}}""", $$"""{"day_first":{{(dayFirst ? "false" : "true")}}}""", "{}"], options);
    }

    [Fact]
    public async Task Nothing_to_change_saves_nothing()
    {
        _lab.Engine.On(Apply, _ => new { changed = false, rows_before = 1, rows_after = 1, columns_before = 2, columns_after = 2, steps = Array.Empty<object>() });
        var sales = await _lab.ImportAsync("sales", "city,n\nPune,1\n");
        var before = Files;

        var outcome = await Cleaning.ApplyAsync(sales.Id, [new(CleaningOperationType.RemoveDuplicates)]);

        Assert.False(outcome.Changed);
        Assert.Equal(sales.Id, outcome.Result.Id);
        Assert.Single(await _lab.Datasets.GetAllAsync());
        Assert.Equal(before, Files);
    }

    [Fact]
    public async Task A_failed_step_says_why_and_leaves_nothing_behind()
    {
        _lab.Engine.Fail(Apply, HttpStatusCode.UnprocessableEntity, "There is no column called 'town'.");
        var sales = await _lab.ImportAsync("sales", "city,n\nPune,1\n");
        var before = Files;

        var error = await Assert.ThrowsAsync<EngineRequestException>(() => Cleaning.ApplyAsync(sales.Id, [new(CleaningOperationType.ImputeMode, ["town"])]));

        Assert.Contains("no column called 'town'", error.Message);
        Assert.Single(await _lab.Datasets.GetAllAsync());
        Assert.Equal(before, Files);
    }

    [Theory]
    [InlineData("outside.csv", "Import it again")]
    [InlineData("work/datasets/gone.csv", "no longer there")]
    public async Task A_file_the_engine_cannot_open_is_explained(string file, string words)
    {
        var sales = await _lab.ImportAsync("sales", "city,n\nPune,1\n");
        if (file == "outside.csv") _lab.Folder.Write(file, "city,n\nPune,1\n");
        using (var command = _lab.Get<SqliteConnectionFactory>().CreateConnection().CreateCommand())
        {
            command.CommandText = "UPDATE datasets SET file_path = $path;";
            command.Parameters.AddWithValue("$path", _lab.Folder[file]);
            command.ExecuteNonQuery();
        }
        var error = await Assert.ThrowsAsync<WorkspaceException>(() => Cleaning.ApplyAsync(sales.Id, [new(CleaningOperationType.RemoveDuplicates)]));
        Assert.Contains(words, error.Message);
        Assert.Empty(_lab.Engine.Requests);
    }

    /// <summary>40 rows: a mostly empty note, prices with gaps, cities with gaps and spaces, and unique e-mails with a gap.</summary>
    private Task<AIMRAN_Data_Science_Lab.Models.Dataset> ImportMessyAsync() => _lab.ImportAsync("messy", "note,price,city,email\n" + string.Concat(
        Enumerable.Range(0, 40).Select(i =>
            $"{(i < 10 ? "x" : "")},{(i == 5 ? "" : 10 + i % 7)},{(i == 6 ? "" : i == 7 ? "Pune " : i == 8 ? "PUNE" : i % 2 == 0 ? "Pune" : "Goa")},{(i == 9 ? "" : $"p{i}@x.org")}\n")));

    [Theory]
    [InlineData(CleaningAggressiveness.Conservative, "TrimWhitespace(city) RemoveDuplicates() DropColumns(note) ImputeMedian(price) ImputeMode(city)")]
    [InlineData(CleaningAggressiveness.Balanced, "TrimWhitespace(city) NormalizeCase(city) RemoveDuplicates() DropColumns(note) ImputeMedian(price) ImputeMode(city) CapOutliers()")]
    [InlineData(CleaningAggressiveness.Aggressive, "TrimWhitespace(city) NormalizeCase(city) RemoveDuplicates() DropColumns(note) ImputeMedian(price) ImputeMode(city) RemoveOutliers()")]
    public async Task Auto_clean_fits_the_data(CleaningAggressiveness strength, string expected)
    {
        var steps = await Cleaning.PlanAsync((await ImportMessyAsync()).Id, strength);
        Assert.Equal(expected, string.Join(" ", steps.Select(s => $"{s.Operation}({string.Join(",", s.Columns ?? [])})")));
    }

    [Fact]
    public async Task Auto_clean_keeps_repeated_rows_when_repeats_are_normal()
    {
        var votes = await _lab.ImportAsync("votes", "city,vote\n" + string.Concat(Enumerable.Range(0, 40).Select(i => i % 2 == 0 ? "Pune,yes\n" : "Goa,no\n")));
        Assert.DoesNotContain(await Cleaning.PlanAsync(votes.Id, CleaningAggressiveness.Balanced), s => s.Operation == CleaningOperationType.RemoveDuplicates);
        Assert.Empty(await Cleaning.PlanAsync(votes.Id, CleaningAggressiveness.Conservative));
    }

    [Fact]
    public async Task Filling_unique_text_with_one_value_is_not_suggested()
    {
        var profile = await _lab.Get<IDataProfilingService>().ProfileDatasetAsync((await ImportMessyAsync()).Id);
        Assert.Contains(profile.Columns[2].Recommendations, r => r.OperationType == CleaningOperationType.ImputeMode);
        Assert.DoesNotContain(profile.Columns[3].Recommendations, r => r.OperationType == CleaningOperationType.ImputeMode);
    }

    [Fact]
    public void The_engine_can_do_every_step_the_lab_offers()
    {
        var folder = new DirectoryInfo(AppContext.BaseDirectory);
        while (!Directory.Exists(Path.Combine(folder!.FullName, "ai-engine"))) folder = folder.Parent;
        var engine = File.ReadAllText(Path.Combine(folder.FullName, "ai-engine", "cleaning_ops.py"));
        var steps = Regex.Matches(Regex.Match(engine, @"for step in \((.*?)\)", RegexOptions.Singleline).Groups[1].Value, @"\w+").Select(m => m.Value);
        Assert.Equal(steps.Order(), Enum.GetNames<CleaningOperationType>().Select(JsonNamingPolicy.SnakeCaseLower.ConvertName).Order());
    }

    [Fact]
    public async Task Every_ready_made_pipeline_can_run()
    {
        // A step without columns must be one that finds its own.
        CleaningOperationType[] needColumns = [CleaningOperationType.DropColumns, CleaningOperationType.ReplaceValues];
        var pipelines = await _lab.Get<ICleaningRuleService>().GetPipelinesAsync(includeTemplates: true);
        Assert.NotEmpty(pipelines);
        Assert.All(pipelines, p => Assert.DoesNotContain(CleaningStep.Of(p), s => s.Columns is null && needColumns.Contains(s.Operation)));
        Assert.Contains(pipelines.SelectMany(CleaningStep.Of), s => s is { Operation: CleaningOperationType.DropMissingColumns, Options: { } o } && Equals(o["threshold"], 0.7));
    }
}
