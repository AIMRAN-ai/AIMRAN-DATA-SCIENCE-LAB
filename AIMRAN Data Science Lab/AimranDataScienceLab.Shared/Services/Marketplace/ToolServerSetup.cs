using System.Text.RegularExpressions;
using AIMRAN_Data_Science_Lab.Services.Agent.Chat;

namespace AIMRAN_Data_Science_Lab.Services.Marketplace;

/// <summary>Something the person fills in before a tool server can start.</summary>
public sealed record ServerField(string Id, string Name, string Description, bool Required, bool Secret, string? Default, IReadOnlyList<string> Choices);

/// <summary>A piece of a command, an environment variable or a header. Its text can hold the marks of fields.</summary>
public sealed record SetupPart(string? Name, string Text);

/// <summary>What a tool server is started with, or where it is reached. For a remote server, Environment holds the headers.</summary>
public sealed record ToolServerStart(string? Program, IReadOnlyList<string> Arguments, IReadOnlyDictionary<string, string> Environment, string? Url);

/// <summary>One way to use a tool server: a program on this computer, or an address elsewhere.</summary>
/// <param name="Source">Where it comes from, in words.</param>
public sealed partial record ToolServerSetup(
    string Source, string? Program, IReadOnlyList<SetupPart> Arguments, IReadOnlyList<SetupPart> Settings, string? Url, bool Sse, IReadOnlyList<ServerField> Fields)
{
    // A character no person types, so what they fill in can never be taken for another field.
    private const char Edge = '\u0001';
    public static string Mark(string field) => Edge + field + Edge;

    public ToolServerStart Fill(IReadOnlyDictionary<string, string> values)
    {
        var filled = new Dictionary<string, string>();
        foreach (var field in Fields)
        {
            var value = values.TryGetValue(field.Id, out var given) ? given : field.Default ?? "";
            if (value.Length == 0 && field.Required) throw new ChatProblem($"Fill in {field.Name}.");
            if (value.Length > 0 && field.Choices.Count > 0 && !field.Choices.Contains(value)) throw new ChatProblem($"{field.Name} must be one of: {string.Join(", ", field.Choices)}.");
            if (value.Any(char.IsControl)) throw new ChatProblem($"{field.Name} must be a single line.");
            filled[field.Id] = value;
        }

        var arguments = Arguments.SelectMany(part => Text(part.Text, filled) is not { } text ? []
            : part.Name is not { } name ? [text] : name.EndsWith('=') ? [name + text] : (string[])[name, text]).ToList();
        // On Windows the program starts through cmd.exe, which gives these a meaning.
        if (OperatingSystem.IsWindows() && Program is not null && arguments.FirstOrDefault(a => a.IndexOfAny(['"', '&', '|', '<', '>', '^', '%', '!']) >= 0) is { } odd)
            throw new ChatProblem($"\"{odd}\" contains a character that can't be passed on safely on Windows.");
        var settings = Settings.Select(part => (Name: part.Name!, Value: Text(part.Text, filled))).Where(s => s.Value is not null).ToDictionary(s => s.Name, s => s.Value!);

        if (Url is null) return new(Program, arguments, settings, null);
        var url = Text(Url, filled.ToDictionary(f => f.Key, f => Uri.EscapeDataString(f.Value))) ?? throw new ChatProblem("Fill in the parts of the address.");
        return Uri.TryCreate(url, UriKind.Absolute, out var uri) && (uri.Scheme == "https" || uri.Scheme == "http" && uri.IsLoopback)
            ? new(null, [], settings, url) : throw new ChatProblem($"{url} isn't a secure address.");
    }

    /// <summary>What will run, for the person to read. Secrets are shown by name only.</summary>
    public string Shown(IReadOnlyDictionary<string, string> values)
    {
        var shown = Fields.ToDictionary(f => f.Id, f =>
            values.TryGetValue(f.Id, out var given) && given.Length > 0 && !f.Secret ? given
            : !f.Secret && !values.ContainsKey(f.Id) && f.Default is { Length: > 0 } usual ? usual
            : f.Required || f.Secret && values.TryGetValue(f.Id, out given) && given.Length > 0 ? $"‹{f.Name}›" : "");
        var lines = new List<string>
        {
            Url is not null ? Text(Url, shown) ?? Url : string.Join(' ', Arguments.SelectMany(p => Text(p.Text, shown) is not { } text ? []
                : p.Name is not { } name ? [Quoted(text)] : name.EndsWith('=') ? [name + Quoted(text)] : (string[])[name, Quoted(text)]).Prepend(Program!))
        };
        lines.AddRange(Settings.Select(s => (s.Name, Value: Text(s.Text, shown))).Where(s => s.Value is not null).Select(s => $"{s.Name}: {s.Value}"));
        return string.Join('\n', lines);
    }

    /// <summary>Null when a field in it is empty: then the whole piece is left out.</summary>
    private static string? Text(string text, IReadOnlyDictionary<string, string> values)
    {
        var empty = false;
        var filled = Marks().Replace(text, match =>
        {
            var value = values.GetValueOrDefault(match.Groups[1].Value, "");
            empty |= value.Length == 0;
            return value;
        });
        return empty ? null : filled;
    }

    private static string Quoted(string text) => text.Any(c => char.IsWhiteSpace(c)) || text.Length == 0 ? $"\"{text}\"" : text;

    [GeneratedRegex("\u0001([^\u0001]+)\u0001")]
    private static partial Regex Marks();
}
