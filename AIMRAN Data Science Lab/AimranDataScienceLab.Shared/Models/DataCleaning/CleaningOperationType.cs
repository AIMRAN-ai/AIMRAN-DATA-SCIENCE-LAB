namespace AIMRAN_Data_Science_Lab.Models.DataCleaning;

/// <summary>The cleaning steps, named as the Python engine names them (cleaning_ops.py).</summary>
public enum CleaningOperationType
{
    DropMissingRows,
    DropMissingColumns,
    DropColumns,
    ImputeMean,
    ImputeMedian,
    ImputeMode,
    ImputeConstant,
    ImputeForwardFill,
    ImputeBackwardFill,
    RemoveOutliers,
    CapOutliers,
    TrimWhitespace,
    NormalizeWhitespace,
    NormalizeCase,
    ReplaceValues,
    ParseNumbers,
    NormalizeDateTime,
    RemoveDuplicates
}
