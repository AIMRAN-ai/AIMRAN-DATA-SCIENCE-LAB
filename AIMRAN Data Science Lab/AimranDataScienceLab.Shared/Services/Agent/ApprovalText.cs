using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace AIMRAN_Data_Science_Lab.Services.Agent;

/// <summary>What a person reads before approving. Nothing in it can be hidden or look like something else.</summary>
public static class ApprovalText
{
    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true, NewLine = "\n", Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public static IEnumerable<(string Name, string Value)> Parts(string arguments)
    {
        using var json = JsonDocument.Parse(arguments);
        foreach (var part in json.RootElement.EnumerateObject().ToList())
            yield return (Line(part.Name), Spell(part.Value.ValueKind == JsonValueKind.String
                ? part.Value.GetString()!.Replace("\r\n", "\n") : JsonSerializer.Serialize(part.Value, Indented), lines: true));
    }

    public static string Line(string text) => Spell(text, lines: false);

    private static string Spell(string text, bool lines)
    {
        var shown = new StringBuilder(text.Length);
        foreach (var rune in text.EnumerateRunes())
        {
            var ordinary = lines && rune.Value is '\n' or '\t' || Rune.GetUnicodeCategory(rune) is not (UnicodeCategory.Control or UnicodeCategory.Format
                or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator or UnicodeCategory.PrivateUse or UnicodeCategory.OtherNotAssigned);
            shown.Append(ordinary ? rune.ToString() : rune.IsBmp ? $"\\u{rune.Value:X4}" : $"\\U{rune.Value:X8}");
        }
        return shown.ToString();
    }
}
