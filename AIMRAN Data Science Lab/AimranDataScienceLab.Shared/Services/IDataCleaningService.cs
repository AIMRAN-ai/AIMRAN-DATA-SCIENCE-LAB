using AIMRAN_Data_Science_Lab.Models;
using AIMRAN_Data_Science_Lab.Models.DataCleaning;

namespace AIMRAN_Data_Science_Lab.Services;

/// <summary>
/// Cleans datasets. Cleaning never changes a file: the result is saved as the dataset's next version.
/// </summary>
public interface IDataCleaningService
{
    /// <summary>Runs the steps in order and saves the result as a new version, or saves nothing if they change nothing.</summary>
    Task<CleaningOutcome> ApplyAsync(Guid datasetId, IReadOnlyList<CleaningStep> steps, CancellationToken cancellationToken = default);

    /// <summary>Chooses steps from what the dataset's profile shows.</summary>
    Task<IReadOnlyList<CleaningStep>> PlanAsync(Guid datasetId, CleaningAggressiveness strength, CancellationToken cancellationToken = default);
}

/// <summary>One cleaning step. Without columns, it works on every column that it suits.</summary>
public sealed record CleaningStep(
    CleaningOperationType Operation,
    IReadOnlyList<string>? Columns = null,
    IReadOnlyDictionary<string, object?>? Options = null)
{
    private const string DayFirst = "day_first";

    /// <summary>Whether this computer writes the day before the month.</summary>
    public static bool DayFirstHere => System.Globalization.CultureInfo.CurrentCulture.DateTimeFormat.ShortDatePattern is var date && date.IndexOf('d') < date.IndexOf('M');

    /// <summary>How to read dates like 03/04/2025, unless the step says it already.</summary>
    public CleaningStep ReadingDates(bool dayFirst) => Operation != CleaningOperationType.NormalizeDateTime || Options?.ContainsKey(DayFirst) == true
        ? this
        : this with { Options = new Dictionary<string, object?>(Options ?? new Dictionary<string, object?>()) { [DayFirst] = dayFirst } };

    public static IReadOnlyList<CleaningStep> Of(CleaningPipeline pipeline) =>
    [
        .. pipeline.Steps.Where(s => s.IsEnabled).OrderBy(s => s.Order).Select(s =>
            new CleaningStep(s.OperationType, s.TargetColumns, s.Parameters.ToDictionary(p => p.Key, p => (object?)p.Value)))
    ];
}

/// <summary>What one step did.</summary>
public sealed record CleaningStepOutcome(
    string Operation, int RowsRemoved, IReadOnlyList<string> ColumnsRemoved, int CellsChanged, IReadOnlyList<string> Details);

/// <summary>What cleaning did. <paramref name="Result"/> is the new version, or the same dataset when nothing changed.</summary>
public sealed record CleaningOutcome(
    Dataset Result, bool Changed, int RowsBefore, int RowsAfter, IReadOnlyList<CleaningStepOutcome> Steps)
{
    public string Summary
    {
        get
        {
            if (!Changed) return "Nothing needed changing, so no new version was saved.";
            var parts = new List<string>();
            void Count(int count, string one, string done)
            {
                if (count > 0) parts.Add($"{count:N0} {one}{(count == 1 ? "" : "s")} {done}");
            }
            Count(RowsBefore - RowsAfter, "row", "removed");
            Count(Steps.Sum(s => s.ColumnsRemoved.Count), "column", "removed");
            Count(Steps.Sum(s => s.CellsChanged), "value", "changed");
            return $"Saved as {Result.Name} v{Result.Version}: {string.Join(", ", parts)}.";
        }
    }
}
