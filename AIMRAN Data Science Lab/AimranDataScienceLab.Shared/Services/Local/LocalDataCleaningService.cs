using System.Text.Json;
using AimranDataScienceLab.Gateway;
using AIMRAN_Data_Science_Lab.Models.DataCleaning;

namespace AIMRAN_Data_Science_Lab.Services.Local;

/// <summary>
/// Plans cleaning here and has the Python engine do it.
/// </summary>
public sealed class LocalDataCleaningService(
    IDatasetService datasets, IDataProfilingService profiling, IPythonEngineClient engine, LabWorkspace workspace) : IDataCleaningService
{
    public async Task<CleaningOutcome> ApplyAsync(
        Guid datasetId, IReadOnlyList<CleaningStep> steps, CancellationToken cancellationToken = default)
    {
        if (steps.Count == 0) throw new ArgumentException("Choose at least one cleaning step.");
        var dataset = await datasets.GetByIdAsync(datasetId, cancellationToken)
            ?? throw new InvalidOperationException("That dataset is no longer in the lab.");
        var source = workspace.FileOf(dataset);
        var output = workspace.NewFile("datasets", $"{dataset.Name} cleaned", ".csv");
        try
        {
            var result = await engine.CleanTableAsync(
                source,
                output,
                [.. steps.Select(s => s.ReadingDates(CleaningStep.DayFirstHere)).Select(s => new PythonCleaningStep(
                    JsonNamingPolicy.SnakeCaseLower.ConvertName(s.Operation.ToString()), s.Columns, s.Options ?? new Dictionary<string, object?>()))],
                cancellationToken);
            if (result.Changed)
                dataset = await datasets.CreateVersionAsync(datasetId, output, cancellationToken);
            else
                workspace.Discard(output);
            return new CleaningOutcome(dataset, result.Changed, result.RowsBefore, result.RowsAfter,
                [.. result.Steps.Select(s => new CleaningStepOutcome(s.Operation, s.RowsRemoved, s.ColumnsRemoved, s.CellsChanged, s.Details))]);
        }
        catch
        {
            workspace.Discard(output);
            throw;
        }
    }

    public async Task<IReadOnlyList<CleaningStep>> PlanAsync(
        Guid datasetId, CleaningAggressiveness strength, CancellationToken cancellationToken = default)
    {
        var profile = await profiling.ProfileDatasetAsync(datasetId, cancellationToken: cancellationToken);
        var mostlyEmpty = strength switch
        {
            CleaningAggressiveness.Conservative => 70,
            CleaningAggressiveness.Aggressive => 30,
            _ => 50
        };
        var kept = profile.Columns.Where(c => c.MissingPercentage <= mostlyEmpty).ToList();
        var steps = new List<CleaningStep>();

        void Add(CleaningOperationType operation, IEnumerable<ColumnProfile>? columns = null)
        {
            string[]? names = columns is null ? null : [.. columns.Select(c => c.Name)];
            if (names is not []) steps.Add(new CleaningStep(operation, names));
        }
        IEnumerable<ColumnProfile> Suggested(CleaningOperationType operation) =>
            kept.Where(c => c.Recommendations.Any(r => r.OperationType == operation));

        // Tidy text first, so rows that differ only in spacing count as duplicates. Remove duplicates before
        // columns are dropped and gaps are filled, because both make different rows look alike.
        Add(CleaningOperationType.TrimWhitespace, Suggested(CleaningOperationType.TrimWhitespace));
        if (strength != CleaningAggressiveness.Conservative)
            Add(CleaningOperationType.NormalizeCase, Suggested(CleaningOperationType.NormalizeCase));
        if (strength == CleaningAggressiveness.Aggressive)
            Add(CleaningOperationType.ParseNumbers, Suggested(CleaningOperationType.ParseNumbers));
        // When many rows repeat, the repeats are probably real records, not mistakes.
        if (profile.DuplicateRows <= profile.RowsRead * 0.1) Add(CleaningOperationType.RemoveDuplicates);
        Add(CleaningOperationType.DropColumns, profile.Columns.Except(kept));
        Add(CleaningOperationType.ImputeMedian, Suggested(CleaningOperationType.ImputeMedian));
        Add(CleaningOperationType.ImputeMode, Suggested(CleaningOperationType.ImputeMode));
        if (strength == CleaningAggressiveness.Aggressive) Add(CleaningOperationType.RemoveOutliers);
        else if (strength == CleaningAggressiveness.Balanced) Add(CleaningOperationType.CapOutliers);
        return steps;
    }
}
