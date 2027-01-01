using System.Globalization;

namespace AIMRAN_Data_Science_Lab.Services.Data;

/// <summary>Reads cells the way the Python engine does, whatever language the computer is set to.</summary>
public static class Cells
{
    /// <summary>Statistics use at most this many rows, so a huge table can't fill the memory.</summary>
    public const int StatisticsRows = 50_000;

    // The words pandas treats as missing, so counts here match what training sees.
    private static readonly HashSet<string> Missing = new(StringComparer.Ordinal)
    {
        "#N/A", "#N/A N/A", "#NA", "-1.#IND", "-1.#QNAN", "-NaN", "-nan", "1.#IND", "1.#QNAN",
        "<NA>", "N/A", "NA", "NULL", "NaN", "None", "n/a", "nan", "null"
    };

    public static bool IsMissing(string value) => string.IsNullOrWhiteSpace(value) || Missing.Contains(value);

    public static bool TryNumber(string value, out double number) =>
        double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out number) && double.IsFinite(number);

    public static bool IsNumber(string value) => TryNumber(value, out _);

    public static bool IsWholeNumber(string value) =>
        long.TryParse(value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out _);

    // "May" and "12" can be read as dates too, but people rarely mean that.
    public static bool IsDate(string value) =>
        value.Length >= 6 && value.Any(char.IsDigit) &&
        DateTime.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.None, out _);

    /// <summary>The value below which this share of the sorted numbers lies, as NumPy and Excel work it out.</summary>
    public static double Quantile(IReadOnlyList<double> sorted, double share)
    {
        var position = share * (sorted.Count - 1);
        var below = (int)position;
        var above = Math.Min(below + 1, sorted.Count - 1);
        return sorted[below] + (position - below) * (sorted[above] - sorted[below]);
    }
}
