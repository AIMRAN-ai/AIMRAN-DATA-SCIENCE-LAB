using AIMRAN_Data_Science_Lab.Models.DataCleaning;
using AIMRAN_Data_Science_Lab.Services.Data;

namespace AIMRAN_Data_Science_Lab.Services.Local;

/// <summary>
/// Local implementation of data profiling service.
/// </summary>
public sealed class LocalDataProfilingService : IDataProfilingService
{
    private readonly IDatasetService _datasetService;
    private readonly List<DataProfile> _savedProfiles = [];
    private readonly object _lock = new();

    public LocalDataProfilingService(IDatasetService datasetService)
    {
        _datasetService = datasetService;
    }

    private static int FindColumnIndex(IReadOnlyList<string> columns, string columnName)
    {
        for (int i = 0; i < columns.Count; i++)
        {
            if (columns[i] == columnName) return i;
        }
        return -1;
    }

    public async Task<DataProfile> ProfileDatasetAsync(
        Guid datasetId,
        ProfilingOptions? options = null,
        IProgress<ProfilingProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var dataset = await _datasetService.GetByIdAsync(datasetId, cancellationToken)
            ?? throw new InvalidOperationException($"Dataset {datasetId} not found.");

        var startTime = DateTime.UtcNow;
        var columnProfiles = new List<ColumnProfile>();

        var preview = await _datasetService.GetPreviewAsync(datasetId, Cells.StatisticsRows, cancellationToken);
        var totalColumns = preview.Columns.Count;

        for (int i = 0; i < totalColumns; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var columnName = preview.Columns[i];

            progress?.Report(new ProfilingProgress
            {
                CurrentColumn = i + 1,
                TotalColumns = totalColumns,
                CurrentColumnName = columnName,
                Phase = "Analyzing",
                PercentComplete = (double)(i + 1) / totalColumns * 100
            });

            columnProfiles.Add(ProfileColumn(preview, columnName, i));
        }

        var duplicates = preview.Rows.Count - preview.Rows.Select(r => string.Join('\u001f', r)).Distinct().Count();

        var profile = new DataProfile
        {
            DatasetId = datasetId,
            DatasetName = dataset.Name,
            TotalRows = preview.TotalRows,
            RowsRead = preview.Rows.Count,
            DuplicateRows = duplicates,
            TotalColumns = totalColumns,
            SizeBytes = dataset.SizeBytes,
            QualityScore = CalculateQualityScore(columnProfiles, preview.Rows.Count, duplicates),
            Columns = columnProfiles,
            Recommendations = [.. columnProfiles.SelectMany(c => c.Recommendations), .. RemoveDuplicates(duplicates)],
            ProfiledAt = DateTime.UtcNow,
            ProfilingDuration = DateTime.UtcNow - startTime
        };

        lock (_lock)
        {
            _savedProfiles.Add(profile);
        }

        return profile;
    }

    public async Task<IReadOnlyList<ColumnProfile>> ProfileColumnsAsync(
        Guid datasetId,
        IEnumerable<string> columns,
        CancellationToken cancellationToken = default)
    {
        var preview = await _datasetService.GetPreviewAsync(datasetId, 1000, cancellationToken);
        var columnList = columns.ToList();
        var profiles = new List<ColumnProfile>();

        foreach (var columnName in columnList)
        {
            var index = FindColumnIndex(preview.Columns, columnName);
            if (index >= 0)
            {
                profiles.Add(ProfileColumn(preview, columnName, index));
            }
        }

        return profiles;
    }

    public async Task<DataProfile> QuickProfileAsync(Guid datasetId, CancellationToken cancellationToken = default)
    {
        return await ProfileDatasetAsync(datasetId, new ProfilingOptions
        {
            CalculateCorrelations = false,
            DetectOutliers = false,
            AnalyzeDistributions = false,
            SampleSize = 100
        }, cancellationToken: cancellationToken);
    }

    public async Task<ColumnTypeDetection> DetectColumnTypeAsync(
        Guid datasetId,
        string column,
        CancellationToken cancellationToken = default)
    {
        var preview = await _datasetService.GetPreviewAsync(datasetId, 500, cancellationToken);
        var index = FindColumnIndex(preview.Columns, column);
        if (index < 0)
            throw new InvalidOperationException($"Column {column} not found.");

        var values = preview.Rows.Select(r => r[index]).Where(v => !string.IsNullOrEmpty(v)).ToList();
        var candidates = new List<TypeCandidate>();

        // Check for integer
        var intCount = values.Count(v => int.TryParse(v, out _));
        if (intCount > 0)
            candidates.Add(new TypeCandidate { Type = ColumnDataType.Integer, Confidence = (double)intCount / values.Count, MatchingValues = intCount });

        // Check for float
        var floatCount = values.Count(v => double.TryParse(v, out _));
        if (floatCount > 0)
            candidates.Add(new TypeCandidate { Type = ColumnDataType.Float, Confidence = (double)floatCount / values.Count, MatchingValues = floatCount });

        // Check for datetime
        var dateCount = values.Count(v => DateTime.TryParse(v, out _));
        if (dateCount > 0)
            candidates.Add(new TypeCandidate { Type = ColumnDataType.DateTime, Confidence = (double)dateCount / values.Count, MatchingValues = dateCount });

        // Check for boolean
        var boolCount = values.Count(v => bool.TryParse(v, out _) || v == "0" || v == "1");
        if (boolCount > 0)
            candidates.Add(new TypeCandidate { Type = ColumnDataType.Boolean, Confidence = (double)boolCount / values.Count, MatchingValues = boolCount });

        // Check for GUID
        var guidCount = values.Count(v => Guid.TryParse(v, out _));
        if (guidCount > 0)
            candidates.Add(new TypeCandidate { Type = ColumnDataType.Guid, Confidence = (double)guidCount / values.Count, MatchingValues = guidCount });

        // Default to string
        candidates.Add(new TypeCandidate { Type = ColumnDataType.String, Confidence = 1.0, MatchingValues = values.Count });

        var bestCandidate = candidates.OrderByDescending(c => c.Confidence).ThenBy(c => c.Type == ColumnDataType.String ? 1 : 0).First();

        return new ColumnTypeDetection
        {
            ColumnName = column,
            DetectedType = bestCandidate.Type,
            Confidence = bestCandidate.Confidence,
            Candidates = candidates.OrderByDescending(c => c.Confidence).ToList(),
            HasMixedTypes = candidates.Count(c => c.Confidence > 0.1) > 2
        };
    }

    public async Task<DistributionAnalysis> AnalyzeDistributionAsync(
        Guid datasetId,
        string column,
        int bucketCount = 20,
        CancellationToken cancellationToken = default)
    {
        var preview = await _datasetService.GetPreviewAsync(datasetId, 1000, cancellationToken);
        var index = FindColumnIndex(preview.Columns, column);
        if (index < 0)
            throw new InvalidOperationException($"Column {column} not found.");

        var numericValues = preview.Rows
            .Select(r => r[index])
            .Where(v => double.TryParse(v, out _))
            .Select(v => double.Parse(v))
            .ToList();

        if (numericValues.Count == 0)
            return new DistributionAnalysis { ColumnName = column, DetectedDistribution = DistributionType.Unknown };

        var min = numericValues.Min();
        var max = numericValues.Max();
        var bucketSize = (max - min) / bucketCount;
        var buckets = new List<DistributionBucket>();

        for (int i = 0; i < bucketCount; i++)
        {
            var lower = min + i * bucketSize;
            var upper = min + (i + 1) * bucketSize;
            var count = numericValues.Count(v => v >= lower && (i == bucketCount - 1 ? v <= upper : v < upper));
            buckets.Add(new DistributionBucket
            {
                LowerBound = lower,
                UpperBound = upper,
                Count = count,
                Percentage = (double)count / numericValues.Count * 100
            });
        }

        var mean = numericValues.Average();
        var variance = numericValues.Sum(v => Math.Pow(v - mean, 2)) / numericValues.Count;
        var stdDev = Math.Sqrt(variance);
        var skewness = numericValues.Sum(v => Math.Pow((v - mean) / stdDev, 3)) / numericValues.Count;
        var kurtosis = numericValues.Sum(v => Math.Pow((v - mean) / stdDev, 4)) / numericValues.Count - 3;

        return new DistributionAnalysis
        {
            ColumnName = column,
            DetectedDistribution = Math.Abs(skewness) < 0.5 && Math.Abs(kurtosis) < 1 ? DistributionType.Normal : DistributionType.Skewed,
            DistributionFitScore = 1 - Math.Min(1, Math.Abs(skewness) / 2),
            Histogram = buckets,
            Skewness = skewness,
            Kurtosis = kurtosis,
            IsNormal = Math.Abs(skewness) < 0.5 && Math.Abs(kurtosis) < 1,
            IsUniform = buckets.All(b => Math.Abs(b.Percentage - 100.0 / bucketCount) < 5)
        };
    }

    public async Task<FrequencyAnalysis> AnalyzeFrequencyAsync(
        Guid datasetId,
        string column,
        int topN = 20,
        CancellationToken cancellationToken = default)
    {
        var preview = await _datasetService.GetPreviewAsync(datasetId, 1000, cancellationToken);
        var index = FindColumnIndex(preview.Columns, column);
        if (index < 0)
            throw new InvalidOperationException($"Column {column} not found.");

        var values = preview.Rows.Select(r => r[index]).ToList();
        var frequencies = values.GroupBy(v => v)
            .Select(g => new ValueFrequency { Value = g.Key, Count = g.Count(), Percentage = (double)g.Count() / values.Count * 100 })
            .OrderByDescending(f => f.Count)
            .ToList();

        return new FrequencyAnalysis
        {
            ColumnName = column,
            UniqueCount = frequencies.Count,
            TotalCount = values.Count,
            TopValues = frequencies.Take(topN).ToList(),
            RareValues = frequencies.Where(f => f.Count == 1).Take(10).ToList()
        };
    }

    public Task<TextPatternAnalysis> AnalyzeTextPatternsAsync(
        Guid datasetId,
        string column,
        CancellationToken cancellationToken = default)
    {
        return Task.FromResult(new TextPatternAnalysis
        {
            ColumnName = column,
            Patterns = [],
            AverageLength = 0,
            MinLength = 0,
            MaxLength = 0
        });
    }

    public async Task<DataQualityScore> CalculateQualityScoreAsync(Guid datasetId, CancellationToken cancellationToken = default)
    {
        var profile = await GetLatestProfileAsync(datasetId, cancellationToken);
        if (profile != null)
            return profile.QualityScore;

        var newProfile = await QuickProfileAsync(datasetId, cancellationToken);
        return newProfile.QualityScore;
    }

    public async Task<IReadOnlyList<DataQualityIssue>> DetectQualityIssuesAsync(
        Guid datasetId,
        DataQualitySeverity minimumSeverity = DataQualitySeverity.Warning,
        CancellationToken cancellationToken = default)
    {
        var profile = await ProfileDatasetAsync(datasetId, cancellationToken: cancellationToken);
        return profile.Columns
            .SelectMany(c => c.Issues)
            .Where(i => i.Severity >= minimumSeverity)
            .ToList();
    }

    public async Task<IReadOnlyList<CleaningRecommendation>> GetCleaningRecommendationsAsync(
        Guid datasetId,
        CancellationToken cancellationToken = default)
    {
        var profile = await ProfileDatasetAsync(datasetId, cancellationToken: cancellationToken);
        return profile.Recommendations;
    }

    public Task<CorrelationMatrix> CalculateCorrelationMatrixAsync(
        Guid datasetId,
        CorrelationMethod method = CorrelationMethod.Pearson,
        CancellationToken cancellationToken = default)
    {
        return Task.FromResult(new CorrelationMatrix { Columns = [], Values = [], Method = method });
    }

    public Task<IReadOnlyList<ColumnCorrelation>> FindHighCorrelationsAsync(
        Guid datasetId,
        double threshold = 0.8,
        CancellationToken cancellationToken = default)
    {
        return Task.FromResult<IReadOnlyList<ColumnCorrelation>>([]);
    }

    public Task<DataDriftInfo> DetectDataDriftAsync(
        Guid currentDatasetId,
        Guid baselineDatasetId,
        CancellationToken cancellationToken = default)
    {
        return Task.FromResult(new DataDriftInfo { DriftScore = 0, ColumnDrifts = [] });
    }

    public Task<ProfileComparison> CompareProfilesAsync(
        DataProfile profile1,
        DataProfile profile2,
        CancellationToken cancellationToken = default)
    {
        return Task.FromResult(new ProfileComparison
        {
            Profile1Id = profile1.Id,
            Profile2Id = profile2.Id,
            OverallSimilarity = 0.9,
            ColumnComparisons = []
        });
    }

    public Task<DataProfile> SaveProfileAsync(DataProfile profile, CancellationToken cancellationToken = default)
    {
        lock (_lock)
        {
            _savedProfiles.Add(profile);
        }
        return Task.FromResult(profile);
    }

    public Task<IReadOnlyList<DataProfile>> GetSavedProfilesAsync(Guid datasetId, CancellationToken cancellationToken = default)
    {
        lock (_lock)
        {
            return Task.FromResult<IReadOnlyList<DataProfile>>(
                _savedProfiles.Where(p => p.DatasetId == datasetId).ToList());
        }
    }

    public Task<DataProfile?> GetLatestProfileAsync(Guid datasetId, CancellationToken cancellationToken = default)
    {
        lock (_lock)
        {
            return Task.FromResult(_savedProfiles
                .Where(p => p.DatasetId == datasetId)
                .OrderByDescending(p => p.ProfiledAt)
                .FirstOrDefault());
        }
    }

    #region Private Helpers

    private static ColumnProfile ProfileColumn(DatasetPreview preview, string columnName, int index)
    {
        var values = preview.Rows.Select(r => r[index]).ToList();
        var present = values.Where(v => !Cells.IsMissing(v)).ToList();
        var missing = values.Count - present.Count;
        var (type, misfits) = InferType(present);
        var numeric = type is ColumnDataType.Integer or ColumnDataType.Float;
        var issues = new List<DataQualityIssue>();
        var fixes = new List<CleaningRecommendation>();

        void Report(DataQualityIssueType issue, int count, int of, string description, double errorAbove = 30, double warnAbove = 5)
        {
            var share = 100.0 * count / of;
            issues.Add(new DataQualityIssue
            {
                Type = issue,
                Severity = share > errorAbove ? DataQualitySeverity.Error : share > warnAbove ? DataQualitySeverity.Warning : DataQualitySeverity.Info,
                Description = description,
                AffectedCount = count,
                AffectedPercentage = share
            });
        }

        void Suggest(CleaningOperationType operation, string description, string rationale) =>
            fixes.Add(new CleaningRecommendation
            {
                OperationType = operation,
                Description = description,
                Rationale = rationale,
                SuggestedParameters = new Dictionary<string, object> { ["column"] = columnName }
            });

        if (missing > 0)
        {
            Report(DataQualityIssueType.MissingValues, missing, values.Count, $"{missing:N0} of {values.Count:N0} values are missing");
            if (missing > values.Count * 0.6)
                Suggest(CleaningOperationType.DropColumns, $"Remove the column {columnName}", "Most of its values are missing.");
            else if (numeric)
                Suggest(CleaningOperationType.ImputeMedian, $"Fill the gaps in {columnName} with its median", "The median isn't pulled around by extreme values.");
            else if (type != ColumnDataType.DateTime && present.Distinct().Count() <= present.Count / 2)
                Suggest(CleaningOperationType.ImputeMode, $"Fill the gaps in {columnName} with its most common value", "The column holds text, so there is no average.");
        }

        if (misfits.Count > 0)
        {
            Report(DataQualityIssueType.InvalidValues, misfits.Count, present.Count,
                $"{misfits.Count:N0} values don't fit a column of type {type}, such as '{Shorten(misfits[0])}'");
            if (numeric)
                Suggest(CleaningOperationType.ParseNumbers, $"Turn {columnName} into numbers", "Values that aren't numbers become missing.");
        }

        double? mean = null, median = null, deviation = null;
        List<double>? quartiles = null;
        List<double> numbers = [];
        var outliers = 0;
        if (numeric)
        {
            foreach (var value in present)
                if (Cells.TryNumber(value, out var number)) numbers.Add(number);
            numbers.Sort();
            var average = numbers.Average();
            mean = average;
            deviation = Math.Sqrt(numbers.Average(v => (v - average) * (v - average)));
            quartiles = [Cells.Quantile(numbers, 0.25), Cells.Quantile(numbers, 0.5), Cells.Quantile(numbers, 0.75)];
            median = quartiles[1];
            var reach = 1.5 * (quartiles[2] - quartiles[0]);
            // With no spread between the quartiles the rule would flag every value that isn't the usual one.
            outliers = reach == 0 ? 0 : numbers.Count(v => v < quartiles[0] - reach || v > quartiles[2] + reach);
            if (outliers > 0)
                Report(DataQualityIssueType.Outliers, outliers, numbers.Count,
                    $"{outliers:N0} values are far from the rest. They may be mistakes or real extremes", errorAbove: 100, warnAbove: 10);
        }

        var inconsistent = 0;
        if (type == ColumnDataType.String)
        {
            var padded = present.Count(v => v != v.Trim());
            if (padded > 0)
            {
                Report(DataQualityIssueType.WhitespaceIssues, padded, present.Count, $"{padded:N0} values start or end with a space");
                Suggest(CleaningOperationType.TrimWhitespace, $"Remove extra spaces in {columnName}", "'Pune ' and 'Pune' count as different values.");
            }
            var odd = OddSpellings(present.Select(v => v.Trim()));
            if (odd.Count > 0)
            {
                Report(DataQualityIssueType.InconsistentFormat, odd.Count, present.Count,
                    $"{odd.Count:N0} values are written in more than one way, such as '{Shorten(odd.Example)}' and '{Shorten(odd.Usual)}'");
                Suggest(CleaningOperationType.NormalizeCase, $"Write each value in {columnName} one way", "Uses the most common spelling of each value.");
            }
            inconsistent = OddSpellings(present).Count;
        }

        return new ColumnProfile
        {
            Name = columnName,
            Index = index,
            DataType = type,
            InferredType = type,
            TotalCount = values.Count,
            MissingCount = missing,
            InvalidCount = misfits.Count,
            InconsistentCount = inconsistent,
            UniqueCount = present.Distinct().Count(),
            Mean = mean,
            Median = median,
            StandardDeviation = deviation,
            Min = numbers.Count > 0 ? numbers[0] : null,
            Max = numbers.Count > 0 ? numbers[^1] : null,
            Percentiles = quartiles,
            OutlierCount = outliers,
            ColumnQualityScore = values.Count == 0 ? 0 : 100.0 * (present.Count - misfits.Count - inconsistent) / values.Count,
            Issues = issues,
            Recommendations = fixes,
            TopValues = present
                .GroupBy(v => v)
                .OrderByDescending(g => g.Count())
                .Take(5)
                .Select(g => new ValueFrequency { Value = g.Key, Count = g.Count(), Percentage = 100.0 * g.Count() / present.Count })
                .ToList()
        };
    }

    /// <summary>Values that differ from a more common one only in capitals or surrounding spaces.</summary>
    private static (int Count, string Example, string Usual) OddSpellings(IEnumerable<string> values)
    {
        var (count, example, usual) = (0, "", "");
        foreach (var word in values.GroupBy(v => v.Trim().ToLowerInvariant()))
        {
            var spellings = word.GroupBy(v => v).OrderByDescending(g => g.Count()).ThenBy(g => g.Key, StringComparer.Ordinal).ToList();
            if (spellings.Count == 1) continue;
            if (count == 0) (example, usual) = (spellings[1].Key, spellings[0].Key);
            count += spellings.Skip(1).Sum(g => g.Count());
        }
        return (count, example, usual);
    }

    /// <summary>The type that fits all values, or at least 95% of them, and the values it doesn't fit.</summary>
    private static (ColumnDataType Type, List<string> Misfits) InferType(List<string> values)
    {
        if (values.Count == 0) return (ColumnDataType.Unknown, []);

        (ColumnDataType Type, Func<string, bool> Fits)[] types =
        [
            (ColumnDataType.Float, Cells.IsNumber),
            (ColumnDataType.Boolean, v => bool.TryParse(v, out _)),
            (ColumnDataType.DateTime, Cells.IsDate),
            (ColumnDataType.Guid, v => Guid.TryParse(v, out _))
        ];
        foreach (var (type, fits) in types)
        {
            var misfits = values.Where(v => !fits(v)).ToList();
            if (misfits.Count > values.Count * 0.05) continue;
            var whole = type == ColumnDataType.Float && values.Where(fits).All(Cells.IsWholeNumber);
            return (whole ? ColumnDataType.Integer : type, misfits);
        }
        return (ColumnDataType.String, []);
    }

    private static DataQualityScore CalculateQualityScore(List<ColumnProfile> columns, int rows, int duplicates)
    {
        if (rows == 0) return new DataQualityScore { Summary = "This table has no rows, so there is nothing to measure." };

        double cells = columns.Sum(c => c.TotalCount);
        var present = Math.Max(1, cells - columns.Sum(c => c.MissingCount));
        var complete = 1 - columns.Sum(c => c.MissingCount) / cells;
        var valid = 1 - columns.Sum(c => c.InvalidCount) / present;
        var consistent = 1 - columns.Sum(c => c.InconsistentCount) / present;
        var unique = 1 - (double)duplicates / rows;
        var overall = Percent(complete * valid * consistent * unique);
        var issues = columns.Sum(c => c.Issues.Count) + (duplicates > 0 ? 1 : 0);

        return new DataQualityScore
        {
            OverallScore = overall,
            CompletenessScore = Percent(complete),
            ValidityScore = Percent(valid),
            ConsistencyScore = Percent(consistent),
            UniquenessScore = Percent(unique),
            Summary = $"{(overall >= 80 ? "Good" : overall >= 60 ? "Fair" : "Needs work")}. {(issues == 1 ? "1 thing" : $"{issues} things")} to look at."
        };
    }

    private static double Percent(double share) => Math.Round(share * 100, 1);

    private static IEnumerable<CleaningRecommendation> RemoveDuplicates(int count) => count == 0 ? [] :
    [
        new CleaningRecommendation
        {
            OperationType = CleaningOperationType.RemoveDuplicates,
            Description = count == 1 ? "Remove 1 repeated row" : $"Remove {count:N0} repeated rows",
            Rationale = "Every value is the same as in an earlier row."
        }
    ];

    private static string Shorten(string text) => text.Length <= 40 ? text : text[..40] + "…";

    #endregion
}
