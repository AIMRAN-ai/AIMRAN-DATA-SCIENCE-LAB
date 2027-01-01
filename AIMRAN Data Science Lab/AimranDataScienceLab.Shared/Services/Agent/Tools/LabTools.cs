using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using AIMRAN_Data_Science_Lab.Models;
using Microsoft.Extensions.DependencyInjection;

namespace AIMRAN_Data_Science_Lab.Services.Agent;

/// <summary>Everything AI can do in the lab, and what the tools share.</summary>
public static partial class LabTools
{
    public static readonly IReadOnlyList<LabTool> All = [.. DatasetTools.All, .. ModelTools.All, .. FileTools.All, .. SystemTools.All, .. MarketplaceTools.All];

    private static readonly JsonSerializerOptions Readable = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.SnakeCaseLower) }
    };

    internal static T Get<T>(this LabToolContext context) where T : notnull => context.Services.GetRequiredService<T>();

    internal static LabToolResult Json(object value) => new(JsonSerializer.Serialize(value, Readable));

    /// <summary>An action that only reads. It needs no looking up first.</summary>
    internal static Func<LabToolContext, CancellationToken, Task<LabAction>> Read(string summary, Func<LabToolContext, CancellationToken, Task<LabToolResult>> run) =>
        (_, _) => Task.FromResult(new LabAction(summary, run));

    internal static async Task<Dataset> DatasetAsync(this LabToolContext context, string argument = "dataset") =>
        Pick("dataset", context.Arguments.Text(argument)!, await context.Get<IDatasetService>().GetAllAsync(), d => d.Id, d => d.Name, d => d.Version, "dataset_list");

    internal static async Task<Project> ProjectAsync(this LabToolContext context) =>
        Pick("project", context.Arguments.Text("project")!, await context.Get<IProjectService>().GetAllAsync(), p => p.Id, p => p.Name, _ => 1, "project_list");

    internal static async Task<Experiment> ExperimentAsync(this LabToolContext context) =>
        Pick("experiment", context.Arguments.Text("experiment")!, await context.Get<IExperimentService>().GetAllAsync(), e => e.Id, e => e.Name, _ => 1, "experiment_list");

    internal static async Task<MlModel> ModelAsync(this LabToolContext context, string? name = null) =>
        Pick("model", name ?? context.Arguments.Text("model")!, await context.Get<IModelService>().GetAllAsync(), m => m.Id, m => m.Name, m => m.Version, "model_list");

    /// <summary>Finds something by id, by name, or by name and version. A name alone means its newest version.</summary>
    private static T Pick<T>(string kind, string wanted, IReadOnlyList<T> all, Func<T, Guid> id, Func<T, string> name, Func<T, int> version, string listTool)
    {
        wanted = wanted.Trim();
        if (Guid.TryParse(wanted, out var guid) && all.Where(x => id(x) == guid).ToList() is [var exact]) return exact;

        var found = all.Where(x => name(x).Equals(wanted, StringComparison.OrdinalIgnoreCase)).ToList();
        if (found.Count == 0 && NameAndVersion().Match(wanted) is { Success: true } match && int.TryParse(match.Groups[2].Value, out var number))
            found = [.. all.Where(x => name(x).Equals(match.Groups[1].Value, StringComparison.OrdinalIgnoreCase) && version(x) == number)];
        if (found.Count > 0)
        {
            var newest = found.Max(version);
            found = [.. found.Where(x => version(x) == newest)];
            if (found is [var only]) return only;
            throw new InvalidOperationException($"There are {found.Count} {kind}s called {wanted}. Give the id instead: {string.Join(", ", found.Select(id))}.");
        }
        var near = all.Where(x => name(x).Contains(wanted, StringComparison.OrdinalIgnoreCase)).Select(name).Distinct().Take(5).ToList();
        throw new InvalidOperationException($"There is no {kind} called \"{wanted}\". " +
            (near.Count > 0 ? $"Did you mean: {string.Join(", ", near)}?" : $"Use {listTool} to see what there is."));
    }

    [GeneratedRegex(@"^(.+?)\s+v(\d+)$", RegexOptions.IgnoreCase)]
    private static partial Regex NameAndVersion();
}
