using System.Globalization;
using AIMRAN_Data_Science_Lab.Models.DataCleaning;
using AIMRAN_Data_Science_Lab.Services;

namespace AimranDataScienceLab.Shared.Tests;

public sealed class ProfilingTests : IDisposable
{
    private readonly TestLab _lab = new();
    public void Dispose() => _lab.Dispose();

    private async Task<DataProfile> ProfileAsync(string csv) =>
        await _lab.Get<IDataProfilingService>().ProfileDatasetAsync((await _lab.ImportAsync("table", csv)).Id);

    private static string Rows(int count, Func<int, string> row) =>
        string.Concat(Enumerable.Range(1, count).Select(i => row(i) + "\n"));

    [Fact]
    public async Task Profile_covers_rows_beyond_the_first_thousand()
    {
        var profile = await ProfileAsync("a,b\n" + Rows(1500, i => i == 1400 ? "1," : $"1,{i}"));
        Assert.Equal((1500, 1500), (profile.TotalRows, profile.RowsRead));
        Assert.Equal(1, profile.Columns[1].MissingCount);
        Assert.Equal(1500, profile.Columns[1].Max);
    }

    [Fact]
    public async Task Numbers_are_read_the_same_way_in_every_language()
    {
        var before = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = new CultureInfo("de-DE");
        try
        {
            var column = (await ProfileAsync("a,b\n1,1.5\n2,2.5\n")).Columns[1];
            Assert.Equal((ColumnDataType.Float, 2.0), (column.DataType, column.Mean));
        }
        finally { CultureInfo.CurrentCulture = before; }
    }

    [Fact]
    public async Task Median_and_quartiles_fall_between_values()
    {
        var column = (await ProfileAsync("a,b\n1,x\n2,x\n3,x\n4,x\n")).Columns[0];
        Assert.Equal(2.5, column.Median);
        Assert.Equal([1.75, 2.5, 3.25], column.Percentiles!);
    }

    [Fact]
    public async Task Whole_numbers_too_big_for_an_int_are_still_whole_numbers() =>
        Assert.Equal(ColumnDataType.Integer, (await ProfileAsync("id,b\n9876543210,1\n9876543211,1\n")).Columns[0].DataType);

    [Fact]
    public async Task Words_that_look_like_months_are_text() =>
        Assert.Equal(ColumnDataType.String, (await ProfileAsync("name,b\nMay,1\nApril,1\n")).Columns[0].DataType);

    [Fact]
    public async Task Missing_means_the_same_as_in_the_engine()
    {
        var column = (await ProfileAsync("a,b\n1,NA\n1,\n1,null\n1, \n1,none\n")).Columns[1];
        Assert.Equal(4, column.MissingCount);
        Assert.Equal("none", Assert.Single(column.TopValues).Value);
    }

    [Fact]
    public async Task A_few_bad_cells_do_not_hide_a_number_column()
    {
        var column = (await ProfileAsync("a,b\n" + Rows(39, i => $"1,{i}") + "1,n/k\n")).Columns[1];
        Assert.Equal((ColumnDataType.Integer, 20.0), (column.DataType, column.Mean));
        var issue = Assert.Single(column.Issues, i => i.Type == DataQualityIssueType.InvalidValues);
        Assert.Equal(1, issue.AffectedCount);
        Assert.Contains("n/k", issue.Description);
    }

    [Fact]
    public async Task Scores_are_measured_from_the_data()
    {
        // 10 rows, 20 cells: 2 missing, 1 of 18 values spelled differently, 1 repeated row.
        var score = (await ProfileAsync(
            "city,n\nPune,1\nPune,2\npune,3\nDelhi,4\nDelhi,4\nDelhi,5\nPune,6\n,7\nDelhi,\nPune,8\n")).QualityScore;
        Assert.Equal(90, score.CompletenessScore);
        Assert.Equal(100, score.ValidityScore);
        Assert.Equal(94.4, score.ConsistencyScore);
        Assert.Equal(90, score.UniquenessScore);
        Assert.Equal(76.5, score.OverallScore);
    }

    [Fact]
    public async Task Clean_data_scores_100_and_needs_nothing()
    {
        var lab = _lab.Get<IDataProfilingService>();
        var dataset = await _lab.ImportAsync("table", "a,b\n1,x\n2,y\n3,z\n");
        Assert.Equal(100, (await lab.ProfileDatasetAsync(dataset.Id)).QualityScore.OverallScore);
        Assert.Empty(await lab.GetCleaningRecommendationsAsync(dataset.Id));
    }

    [Fact]
    public async Task A_table_without_rows_has_no_made_up_statistics()
    {
        var profile = await ProfileAsync("a,b\n");
        Assert.All(profile.Columns, c => Assert.Null(c.Mean));
        Assert.Equal(0, profile.QualityScore.OverallScore);
        Assert.Contains("no rows", profile.QualityScore.Summary);
    }

    [Fact]
    public async Task Recommendations_name_the_column_they_are_for()
    {
        var dataset = await _lab.ImportAsync("table", "n,city\n1,Pune\n,pune \n3,Delhi\n3,Delhi\n");
        var found = await _lab.Get<IDataProfilingService>().GetCleaningRecommendationsAsync(dataset.Id);
        Assert.Equal(
            [
                (CleaningOperationType.ImputeMedian, "n"),
                (CleaningOperationType.TrimWhitespace, "city"),
                (CleaningOperationType.NormalizeCase, "city"),
                (CleaningOperationType.RemoveDuplicates, "")
            ],
            found.Select(r => (r.OperationType, r.SuggestedParameters.GetValueOrDefault("column") as string ?? "")));
    }

    [Fact]
    public async Task Modified_z_score_finds_a_clear_outlier()
    {
        // Median 5, typical distance 1: 11 scores 0.6745 * 6 = 4.05, which is over 3.5.
        var dataset = await _lab.ImportAsync("table", "a,b\n1,4\n1,5\n1,6\n1,4\n1,5\n1,6\n1,11\n1,4\n1,6\n");
        var found = await _lab.Get<IOutlierDetectionService>().DetectOutliersAsync(dataset.Id, OutlierDetectionMethod.ModifiedZScore);
        Assert.Equal(OutlierDetectionMethod.ModifiedZScore, found.Method);
        var column = Assert.Single(found.ColumnResults);
        Assert.Equal((6, 11.0), (Assert.Single(column.Outliers).RowIndex, column.Outliers[0].Value));
        Assert.Equal(5 + 3.5 / 0.6745, column.Bounds!.UpperBound, 6);
    }

    [Fact]
    public async Task Outlier_rate_counts_every_numeric_column()
    {
        var dataset = await _lab.ImportAsync("table", "a,b\n" + Rows(99, i => $"{i % 5},{i}") + "500,50\n");
        var found = await _lab.Get<IOutlierDetectionService>().DetectOutliersAsync(dataset.Id, OutlierDetectionMethod.IQR);
        Assert.Equal((1, 0.5), (found.TotalOutliersDetected, found.OutlierPercentage));
    }
}
