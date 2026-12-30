using System.Text;
using System.Text.Json;

namespace AIMRAN_Data_Science_Lab.Services.Data;

/// <summary>The first rows of a table, with the number of rows in the whole file.</summary>
public sealed record TableSlice(
    IReadOnlyList<string> Columns,
    IReadOnlyList<IReadOnlyList<string>> Rows,
    int TotalRows)
{
    /// <summary>
    /// False when other programs would read the file differently, because of its separator, its text encoding,
    /// or blank or repeated column names.
    /// </summary>
    public bool IsStandard { get; init; } = true;
}

/// <summary>
/// Reads CSV, TSV and JSON tables as people really export them, without needing an engine.
/// A file it can't read without guessing is refused with a message that says why.
/// </summary>
public static class TableReader
{
    /// <summary>The Python engine refuses larger tables, so the lab does too.</summary>
    public const long MaxBytes = 64L * 1024 * 1024;

    public const string SupportedTypes = "Use a CSV, TSV, JSON, Parquet or Excel (.xlsx) file.";

    static TableReader() => Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

    public static bool CanRead(string path) => Extension(path) is ".csv" or ".tsv" or ".json";

    public static Task<TableSlice> ReadAsync(string path, int maxRows, CancellationToken ct = default)
    {
        if (!CanRead(path)) throw new InvalidDataException(SupportedTypes);
        CheckSize(path);
        return Task.Run(() => Extension(path) == ".json"
            ? ReadJson(path, maxRows, ct)
            : ReadDelimited(path, maxRows, ct), ct);
    }

    public static void CheckSize(string path)
    {
        var info = new FileInfo(path);
        if (!info.Exists) throw new FileNotFoundException($"There is no file at {path}.", path);
        if (info.Length > MaxBytes)
            throw new InvalidDataException($"This file is {info.Length / 1048576} MB. The lab reads tables up to 64 MB.");
    }

    /// <summary>Writes a new comma-separated UTF-8 file. Never replaces an existing one.</summary>
    public static async Task WriteCsvAsync(
        string path, IReadOnlyList<string> columns, IEnumerable<IReadOnlyList<string>> rows, CancellationToken ct = default)
    {
        await using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, useAsync: true);
        await using var writer = new StreamWriter(stream, new UTF8Encoding(false));
        await writer.WriteAsync(Line(columns));
        foreach (var row in rows)
        {
            ct.ThrowIfCancellationRequested();
            await writer.WriteAsync(Line(row));
        }

        // A lone empty cell is written as "" because readers skip blank lines.
        static string Line(IReadOnlyList<string> cells) =>
            (cells is [""] ? "\"\"" : string.Join(',', cells.Select(Quote))) + "\n";
        static string Quote(string cell) =>
            cell.AsSpan().IndexOfAny(",\"\r\n") < 0 ? cell : '"' + cell.Replace("\"", "\"\"") + '"';
    }

    /// <summary>Opens the file even while Excel has it open.</summary>
    private static FileStream Open(string path) =>
        new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

    private static string Extension(string path) => Path.GetExtension(path).ToLowerInvariant();

    private static TableSlice ReadDelimited(string path, int maxRows, CancellationToken ct)
    {
        try
        {
            return ReadDelimited(path, new UTF8Encoding(false, throwOnInvalidBytes: true), maxRows, ct);
        }
        catch (DecoderFallbackException)
        {
            // Excel's plain "CSV" on Windows is Windows-1252, not UTF-8.
            return ReadDelimited(path, Encoding.GetEncoding(1252), maxRows, ct);
        }
    }

    private static TableSlice ReadDelimited(string path, Encoding encoding, int maxRows, CancellationToken ct)
    {
        var separator = Extension(path) == ".tsv" ? '\t' : FindSeparator(path, encoding);
        using var reader = new StreamReader(Open(path), encoding, detectEncodingFromByteOrderMarks: true, 65536);
        using var records = Records(reader, separator).GetEnumerator();
        if (!records.MoveNext()) throw new InvalidDataException("This file is empty.");

        var header = records.Current.Cells;
        var used = new bool[header.Count];
        var rows = new List<List<string>>();
        var total = 0;
        while (records.MoveNext())
        {
            if (total % 1024 == 0) ct.ThrowIfCancellationRequested();
            var (line, cells) = records.Current;
            if (cells.Count > header.Count)
            {
                if (cells.Skip(header.Count).Any(c => !string.IsNullOrWhiteSpace(c)))
                    throw new InvalidDataException(
                        $"Line {line} has {cells.Count} values but the header has {header.Count}. " +
                        "Look for a missing quote or an extra separator.");
                cells.RemoveRange(header.Count, cells.Count - header.Count);
            }
            while (cells.Count < header.Count) cells.Add("");
            for (var i = 0; i < used.Length; i++) used[i] |= cells[i].Length > 0;
            if (rows.Count < maxRows) rows.Add(cells);
            total++;
        }

        // Spreadsheets often export empty columns on the right. Drop those; name the rest.
        var keep = Enumerable.Range(0, header.Count)
            .Where(i => used[i] || !string.IsNullOrWhiteSpace(header[i])).ToArray();
        var names = Names(keep.Select(i => (header[i], i)).ToArray());
        return new TableSlice(
            names,
            keep.Length == header.Count ? rows : [.. rows.Select(r => keep.Select(i => r[i]).ToList())],
            total)
        {
            IsStandard = encoding is UTF8Encoding && names.SequenceEqual(header) &&
                         separator == (Extension(path) == ".tsv" ? '\t' : ',')
        };
    }

    private static List<string> Names((string Name, int Index)[] header)
    {
        var taken = header.Select(h => h.Name).Where(n => !string.IsNullOrWhiteSpace(n)).ToHashSet();
        var seen = new HashSet<string>();
        var names = new List<string>();
        foreach (var (name, index) in header)
        {
            var wanted = string.IsNullOrWhiteSpace(name) ? $"column_{index + 1}" : name;
            var unique = wanted;
            for (var n = 2; seen.Contains(unique) || (unique != name && taken.Contains(unique)); n++) unique = $"{wanted}_{n}";
            seen.Add(unique);
            names.Add(unique);
        }
        return names;
    }

    /// <summary>The separator that appears most often in the header, outside quotes.</summary>
    private static char FindSeparator(string path, Encoding encoding)
    {
        const string candidates = ",;\t|";
        var counts = new int[candidates.Length];
        var quoted = false;
        using var reader = new StreamReader(Open(path), encoding, detectEncodingFromByteOrderMarks: true);
        for (int next; (next = reader.Read()) >= 0;)
        {
            var c = (char)next;
            if (c == '"') quoted = !quoted;
            else if (!quoted && c is '\r' or '\n') break;
            else if (!quoted && candidates.IndexOf(c) is >= 0 and var i) counts[i]++;
        }
        return candidates[Array.IndexOf(counts, counts.Max())];
    }

    private static IEnumerable<(int Line, List<string> Cells)> Records(TextReader reader, char separator)
    {
        var cells = new List<string>();
        var cell = new StringBuilder();
        int line = 1, start = 1, quoteLine = 0;
        bool quoted = false, wasQuoted = false;
        for (int next; (next = reader.Read()) >= 0;)
        {
            var c = (char)next;
            if (quoted)
            {
                if (c == '"')
                {
                    if (reader.Peek() == '"') cell.Append((char)reader.Read());
                    else quoted = false;
                    continue;
                }
                if (c == '\n' || (c == '\r' && reader.Peek() != '\n')) line++;
                cell.Append(c);
            }
            else if (c == '"' && cell.Length == 0 && !wasQuoted)
            {
                quoted = wasQuoted = true;
                quoteLine = line;
            }
            else if (c == separator)
            {
                EndCell();
            }
            else if (c is '\r' or '\n')
            {
                if (c == '\r' && reader.Peek() == '\n') reader.Read();
                var blank = cells.Count == 0 && cell.Length == 0 && !wasQuoted;
                EndCell();
                if (!blank) yield return (start, cells);
                cells = [];
                start = ++line;
            }
            else
            {
                cell.Append(c);
            }
        }
        if (quoted) throw new InvalidDataException($"Line {quoteLine} opens a quote that is never closed.");
        if (cells.Count > 0 || cell.Length > 0 || wasQuoted)
        {
            EndCell();
            yield return (start, cells);
        }

        void EndCell()
        {
            cells.Add(cell.ToString());
            cell.Clear();
            wasQuoted = false;
        }
    }

    private static TableSlice ReadJson(string path, int maxRows, CancellationToken ct)
    {
        const string shape = "Use a JSON list of records, like [{\"name\": \"Ana\", \"age\": 31}].";
        JsonDocument document;
        try
        {
            using var stream = Open(path);
            document = JsonDocument.Parse(stream);
        }
        catch (JsonException error)
        {
            throw new InvalidDataException($"This is not valid JSON (line {(error.LineNumber ?? 0) + 1}). {shape}", error);
        }
        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Array || root.EnumerateArray().Any(r => r.ValueKind != JsonValueKind.Object))
                throw new InvalidDataException(shape);
            var columns = new List<string>();
            var index = new Dictionary<string, int>();
            foreach (var property in root.EnumerateArray().SelectMany(r => r.EnumerateObject()))
                if (index.TryAdd(property.Name, columns.Count)) columns.Add(property.Name);
            if (columns.Count == 0) throw new InvalidDataException("This file has no rows.");

            var rows = new List<string[]>();
            foreach (var record in root.EnumerateArray().Take(maxRows))
            {
                ct.ThrowIfCancellationRequested();
                var row = Enumerable.Repeat("", columns.Count).ToArray();
                foreach (var property in record.EnumerateObject()) row[index[property.Name]] = Text(property.Value);
                rows.Add(row);
            }
            return new TableSlice(columns, rows, root.GetArrayLength());
        }

        static string Text(JsonElement value) => value.ValueKind switch
        {
            JsonValueKind.String => value.GetString()!,
            JsonValueKind.Null => "",
            _ => value.GetRawText()
        };
    }
}
