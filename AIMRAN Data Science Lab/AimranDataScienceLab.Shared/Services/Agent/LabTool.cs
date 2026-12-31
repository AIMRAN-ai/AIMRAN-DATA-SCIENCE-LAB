using System.Text.Json;
using System.Text.Json.Nodes;
using AIMRAN_Data_Science_Lab.Models.Auth;

namespace AIMRAN_Data_Science_Lab.Services.Agent;

public enum ToolRisk
{
    /// <summary>Only reads.</summary>
    Free,
    /// <summary>Changes something that one click undoes.</summary>
    Undoable,
    /// <summary>Waits until the person approves.</summary>
    Ask,
    /// <summary>Never runs.</summary>
    Blocked
}

public enum ToolType { Text, Integer, Number, Flag, List, Object }

/// <summary>Who is asking. Client is the name shown to the person; Channel is the connection or chat it came through.</summary>
public sealed record LabCaller(Guid UserId, string Client, string Channel);

public sealed record LabToolResult(string Text, bool IsError = false, byte[]? Image = null)
{
    /// <summary>The call this came from, once it has ended.</summary>
    public string? CallId { get; init; }
    public bool CanUndo { get; init; }

    public static LabToolResult Error(string text) => new(text, IsError: true);
}

/// <summary>Something AI can do in the lab.</summary>
/// <param name="Risk">The least risk of any call. One call can ask for approval when its arguments make it riskier.</param>
/// <param name="Prepare">
/// Looks up what the call is about, without changing anything. The returned action keeps what it found,
/// so what runs after approval is what the person was shown.
/// </param>
public sealed record LabTool(
    string Name, string Title, string Description, IReadOnlyList<ToolParameter> Parameters, AimranPermission Permission, ToolRisk Risk,
    Func<LabToolContext, CancellationToken, Task<LabAction>> Prepare)
{
    /// <summary>For a question about other calls: answered at once, given how long the caller will wait, and not logged as an action.</summary>
    internal Func<LabToolContext, TimeSpan, CancellationToken, Task<LabToolResult>>? Answer { get; init; }

    /// <summary>For a tool from an added tool server, which checks its arguments itself. Parameters is empty then.</summary>
    internal JsonObject? OwnSchema { get; init; }

    public JsonObject Schema() => OwnSchema?.DeepClone().AsObject() ?? ToolParameter.ObjectSchema(Parameters);

    /// <summary>Says what is wrong with the arguments, or returns null.</summary>
    public string? Problem(JsonElement arguments)
    {
        if (OwnSchema is null) return ToolParameter.Problem(Parameters, arguments);
        if (arguments.ValueKind != JsonValueKind.Object) return "The arguments must be an object.";
        return arguments.EnumerateObject().GroupBy(a => a.Name).FirstOrDefault(g => g.Count() > 1) is { } twice ? $"\"{twice.Key}\" is given twice." : null;
    }
}

/// <param name="Summary">What will happen, as a short phrase for the approval card and the activity list.</param>
/// <param name="Run">Gets a new context, because the window that asked may be closed by the time the person approves.</param>
public sealed record LabAction(string Summary, Func<LabToolContext, CancellationToken, Task<LabToolResult>> Run, bool Ask = false);

/// <param name="Services">The services of the person's open window.</param>
public sealed record LabToolContext(LabCaller Caller, AimranUser User, IServiceProvider Services, LabArguments Arguments)
{
    private readonly UndoScope? _undo;

    /// <summary>Where the tool reports what it changes.</summary>
    public UndoScope Undo
    {
        get => _undo ?? throw new InvalidOperationException("A tool that only reads can't change anything.");
        init => _undo = value;
    }
}

public sealed record ToolParameter(
    string Name, ToolType Type, string Description, bool Required = false, double? Min = null, double? Max = null,
    IReadOnlyList<string>? Choices = null, ToolParameter? Items = null, IReadOnlyList<ToolParameter>? Fields = null)
{
    public static JsonObject ObjectSchema(IReadOnlyList<ToolParameter> parameters) => new()
    {
        ["type"] = "object",
        ["properties"] = new JsonObject(parameters.Select(p => KeyValuePair.Create<string, JsonNode?>(p.Name, p.Schema()))),
        ["required"] = new JsonArray([.. parameters.Where(p => p.Required).Select(p => (JsonNode)p.Name)]),
        ["additionalProperties"] = false
    };

    private JsonObject Schema()
    {
        var schema = Type == ToolType.Object && Fields is not null ? ObjectSchema(Fields) : new JsonObject
        {
            ["type"] = Type switch
            {
                ToolType.Text => "string",
                ToolType.Integer => "integer",
                ToolType.Number => "number",
                ToolType.Flag => "boolean",
                ToolType.List => "array",
                _ => "object"
            }
        };
        schema["description"] = Description;
        if (Min is { } min) schema["minimum"] = min;
        if (Max is { } max) schema["maximum"] = max;
        if (Choices is not null) schema["enum"] = new JsonArray([.. Choices.Select(c => (JsonNode)c)]);
        if (Items is not null) schema["items"] = Items.Schema();
        return schema;
    }

    /// <summary>Says what is wrong with the values, or returns null.</summary>
    public static string? Problem(IReadOnlyList<ToolParameter> parameters, JsonElement values, string where = "")
    {
        if (values.ValueKind != JsonValueKind.Object) return $"{(where == "" ? "The arguments" : where)} must be an object.";
        var prefix = where == "" ? "" : where + ".";
        var seen = new HashSet<string>();
        foreach (var value in values.EnumerateObject())
        {
            if (!seen.Add(value.Name)) return $"\"{prefix}{value.Name}\" is given twice.";
            var parameter = parameters.FirstOrDefault(p => p.Name == value.Name);
            if (parameter is null)
                return $"There is no argument \"{prefix}{value.Name}\". Use: {string.Join(", ", parameters.Select(p => p.Name))}.";
            if (value.Value.ValueKind == JsonValueKind.Null && !parameter.Required) continue;
            if (parameter.Problem(value.Value, prefix + value.Name) is { } problem) return problem;
        }
        var missing = parameters.FirstOrDefault(p => p.Required && !seen.Contains(p.Name));
        return missing is null ? null : $"\"{prefix}{missing.Name}\" is missing. {missing.Description}";
    }

    private string? Problem(JsonElement value, string where)
    {
        switch (Type)
        {
            case ToolType.Text:
                if (value.ValueKind != JsonValueKind.String) return $"\"{where}\" must be text.";
                return Choices is null || Choices.Contains(value.GetString()!) ? null : $"\"{where}\" must be one of: {string.Join(", ", Choices)}.";
            case ToolType.Flag:
                return value.ValueKind is JsonValueKind.True or JsonValueKind.False ? null : $"\"{where}\" must be true or false.";
            case ToolType.Integer or ToolType.Number:
                if (value.ValueKind != JsonValueKind.Number || !value.TryGetDouble(out var number) || !double.IsFinite(number))
                    return $"\"{where}\" must be a number.";
                if (Type == ToolType.Integer && (number != Math.Floor(number) || Math.Abs(number) > int.MaxValue)) return $"\"{where}\" must be a whole number.";
                if (number < Min) return $"\"{where}\" must be at least {Min}.";
                return number > Max ? $"\"{where}\" must be at most {Max}." : null;
            case ToolType.List:
                if (value.ValueKind != JsonValueKind.Array) return $"\"{where}\" must be a list.";
                return Items is null ? null : value.EnumerateArray().Select((item, i) => Items.Problem(item, $"{where}[{i}]")).FirstOrDefault(p => p is not null);
            default:
                if (Fields is not null) return Problem(Fields, value, where);
                return value.ValueKind == JsonValueKind.Object ? null : $"\"{where}\" must be an object.";
        }
    }
}

/// <summary>Arguments that passed the tool's checks.</summary>
public sealed class LabArguments
{
    private readonly Dictionary<string, JsonElement> _values;

    public LabArguments(LabTool tool, JsonElement values)
    {
        _values = values.EnumerateObject().Where(v => v.Value.ValueKind != JsonValueKind.Null).ToDictionary(v => v.Name, v => v.Value.Clone());
        // One order, so that the same call written differently is still the same call.
        Json = JsonSerializer.Serialize(tool.OwnSchema is not null ? values.EnumerateObject().OrderBy(v => v.Name, StringComparer.Ordinal).ToDictionary(v => v.Name, v => v.Value)
            : tool.Parameters.Where(p => _values.ContainsKey(p.Name)).ToDictionary(p => p.Name, p => _values[p.Name]));
    }

    public string Json { get; }
    public bool Has(string name) => _values.ContainsKey(name);
    public string? Text(string name) => _values.TryGetValue(name, out var value) ? value.GetString() : null;
    public double? Number(string name) => _values.TryGetValue(name, out var value) ? value.GetDouble() : null;
    public int? Whole(string name) => (int?)Number(name);
    public bool Flag(string name) => _values.TryGetValue(name, out var value) && value.GetBoolean();
    public JsonElement? Element(string name) => _values.TryGetValue(name, out var value) ? value : null;
    public IReadOnlyList<string>? Texts(string name) =>
        _values.TryGetValue(name, out var value) ? [.. value.EnumerateArray().Select(v => v.GetString()!)] : null;
}
