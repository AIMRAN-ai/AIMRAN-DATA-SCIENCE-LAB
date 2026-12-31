using AIMRAN_Data_Science_Lab.Models.Auth;
using AIMRAN_Data_Science_Lab.Services.Agent.Chat;
using AIMRAN_Data_Science_Lab.Services.Marketplace;

namespace AIMRAN_Data_Science_Lab.Services.Agent;

internal static class MarketplaceTools
{
    private static readonly Dictionary<string, string> Nothing = [];

    public static readonly LabTool[] All =
    [
        new("marketplace_search", "Search the marketplace", "Finds things to add to the lab. The words are sent to the public source.",
            [
                new("kind", ToolType.Text, "tool_server: tools for AI (MCP). model: Hugging Face. python_package: PyPI, by exact name only.", Required: true, Choices: ["tool_server", "model", "python_package"]),
                new("query", ToolType.Text, "A word or two, or the exact package name.", Required: true)
            ], AimranPermission.ViewExtensions, ToolRisk.Free,
            LabTools.Read("Search the marketplace", async (context, ct) =>
            {
                var query = context.Arguments.Text("query")!;
                return context.Arguments.Text("kind") switch
                {
                    "tool_server" => LabTools.Json((await context.Get<ToolServerRegistry>().SearchAsync(query, ct)).Select(s => new
                    {
                        s.Name, s.Title, s.Version, s.Description, CanAdd = Simple(s) is not null,
                        Note = s.WhyNot ?? (Simple(s) is null ? "The person must fill in settings first, on the Marketplace page." : null)
                    })),
                    "model" => LabTools.Json(await context.Get<HuggingFaceModels>().SearchAsync(query, ct)),
                    _ => await context.Get<PythonPackageIndex>().FindAsync(query, ct) is { } package ? LabTools.Json(package)
                        : LabToolResult.Error($"PyPI has no package called {query}. It can only be looked up by its exact name.")
                };
            })),

        new("tool_server_add", "Add a tool server", "Adds an AI tool server from the MCP registry. Its tools can be used from the next chat on. Find it with marketplace_search first.",
            [new("name", ToolType.Text, "Its exact name, such as io.github.example/server.", Required: true)], AimranPermission.InstallExtension, ToolRisk.Ask,
            async (context, ct) =>
            {
                var name = context.Arguments.Text("name")!;
                var listing = (await context.Get<ToolServerRegistry>().SearchAsync(name, ct)).FirstOrDefault(s => s.Name == name)
                    ?? throw new InvalidOperationException($"The registry has no tool server called {name}.");
                var setup = Simple(listing) ?? throw new InvalidOperationException(listing.WhyNot is { } why ? $"{listing.Title} can't be added. {why}"
                    : $"{listing.Title} needs settings that only the person can fill in. Ask them to add it on the Marketplace page.");
                return new LabAction($"Add the tool server {listing.Title} ({listing.Name}). {setup.Source} The lab will use: {setup.Shown(Nothing).Replace("\n", "; ")}", async (running, stop) =>
                {
                    var added = await running.Get<ToolServers>().AddAsync(running.User.UserId, listing, setup, Nothing, stop);
                    return new LabToolResult($"Added. It offers {added.Tools!.Count} tools, from the next chat on. The person approves each use.");
                });
            }),

        new("model_download", "Download a model", "Downloads a public model from Hugging Face: into the lab's folder, or one GGUF file into Ollama to chat with. Files that can run code are left out.",
            [
                new("model", ToolType.Text, "Its name, such as distilbert/distilbert-base-uncased.", Required: true),
                new("gguf", ToolType.Text, "The GGUF file for Ollama. If it is left out, the model's other files go into the lab's folder.")
            ], AimranPermission.InstallExtension, ToolRisk.Ask,
            async (context, ct) =>
            {
                var model = await context.Get<HuggingFaceModels>().DetailsAsync(context.Arguments.Text("model")!, ct);
                var license = model.License.Length > 0 ? $"license {model.License}" : "no license named";
                if (context.Arguments.Text("gguf") is { } name)
                {
                    var file = model.Ggufs.FirstOrDefault(f => f.Name == name)
                        ?? throw new InvalidOperationException($"{model.Id} has no such file for Ollama. It has: {string.Join(", ", model.Ggufs.Select(f => f.Name))}");
                    return new LabAction($"Download {file.Name} of {model.Id} from Hugging Face into Ollama ({HuggingFaceModels.Bytes(file.Size)}, {license})", async (running, stop) =>
                    {
                        await running.Get<OllamaChat>().PullAsync(model.OllamaName(file), null, stop);
                        return new LabToolResult($"Ollama has it as {model.OllamaName(file)}.");
                    });
                }
                if (model.Gated || model.Files.Count == 0)
                    throw new InvalidOperationException(model.Gated ? $"The owner of {model.Id} asks people to sign in and agree first. The person can do that on its page."
                        : $"{model.Id} has no files the lab can download safely. GGUF files for Ollama: {(model.Ggufs.Count > 0 ? string.Join(", ", model.Ggufs.Select(f => f.Name)) : "none")}.");
                return new LabAction($"Download {model.Id} from Hugging Face into the lab's folder ({model.Files.Count} files, {HuggingFaceModels.Bytes(model.Size)}, {license})", async (running, stop) =>
                    new LabToolResult($"Saved in {await running.Get<HuggingFaceModels>().DownloadAsync(model, null, stop)}."));
            })
    ];

    /// <summary>The first way to start it that needs nothing from the person.</summary>
    private static ToolServerSetup? Simple(ToolServerListing listing) => listing.Setups.FirstOrDefault(s => s.Fields.All(f => !f.Required || f.Default is { Length: > 0 }));
}
