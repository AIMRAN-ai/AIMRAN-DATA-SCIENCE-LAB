using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using AIMRAN_Data_Science_Lab.Services.Agent.Chat;

namespace AIMRAN_Data_Science_Lab.Services.Marketplace;

public sealed record ModelListing(string Id, string Task, long Downloads, bool Gated, bool HasGguf);

public sealed record ModelFile(string Name, long Size, string? Sha256);

/// <param name="Files">What a download brings.</param>
/// <param name="LeftOut">Files that can run code when a program opens them.</param>
/// <param name="Ggufs">Files Ollama can run.</param>
public sealed record ModelDetails(string Id, string Revision, string License, bool Gated, IReadOnlyList<ModelFile> Files, IReadOnlyList<string> LeftOut, IReadOnlyList<ModelFile> Ggufs)
{
    public string Page => $"https://huggingface.co/{Id}";
    public long Size => Files.Sum(f => f.Size);
    /// <summary>What Ollama calls this file of the model.</summary>
    public string OllamaName(ModelFile gguf) => $"hf.co/{Id}:{gguf.Name}";
}

/// <summary>Models on Hugging Face. Only public ones: the lab keeps no Hugging Face key.</summary>
public sealed partial class HuggingFaceModels(HttpClient http, LabWorkspace workspace)
{
    private const string Source = "Hugging Face";
    private static readonly string[] Data = [".safetensors", ".onnx", ".tflite", ".json", ".jsonl", ".txt", ".md", ".model", ".tiktoken", ".jinja", ".csv", ".yaml", ".yml"];
    private static readonly string[] CanRunCode = [".bin", ".pt", ".pth", ".pkl", ".pickle", ".ckpt", ".joblib", ".npy", ".npz", ".h5", ".keras", ".msgpack", ".py", ".sh", ".nemo", ".mar"];

    public async Task<IReadOnlyList<ModelListing>> SearchAsync(string query, CancellationToken ct)
    {
        var found = await http.ReadAsync(Source, $"https://huggingface.co/api/models?limit=30&sort=downloads&direction=-1&search={Uri.EscapeDataString(query.Trim())}", ct);
        if (found.ValueKind != JsonValueKind.Array) throw new ChatProblem($"{Source} sent an answer the lab can't read.");
        return [.. from m in found.EnumerateArray()
                   let id = m.TextAt("id") where id is not null && Repository().IsMatch(id)
                   select new ModelListing(id, m.TextAt("pipeline_tag") ?? "", Number(m.At("downloads")), IsGated(m), m.ListAt("tags").Any(t => t.GetString() == "gguf"))];
    }

    public async Task<ModelDetails> DetailsAsync(string id, CancellationToken ct)
    {
        if (!Repository().IsMatch(id)) throw new ChatProblem($"\"{id}\" isn't the name of a model on Hugging Face.");
        JsonElement model;
        try { model = await http.ReadAsync(Source, $"https://huggingface.co/api/models/{id}?blobs=true", ct); }
        catch (ChatProblem problem) when (problem.Status is 401 or 403 or 404) { throw new ChatProblem($"There is no public model \"{id}\" on Hugging Face.", problem); }
        var revision = model.TextAt("sha") is { } sha && Commit().IsMatch(sha) ? sha : throw new ChatProblem($"{Source} sent an answer the lab can't read.");
        var files = model.ListAt("siblings").Select(f => new ModelFile(f.TextAt("rfilename") ?? "", Number(f.At("size")), f.TextAt("lfs", "sha256"))).Where(f => f.Name.Length > 0).ToList();
        bool Is(ModelFile file, string[] kinds) => kinds.Contains(Path.GetExtension(file.Name).ToLowerInvariant());
        return new(model.TextAt("id") ?? id, revision, model.TextAt("cardData", "license") ?? "", IsGated(model),
            [.. files.Where(f => Is(f, Data))], [.. files.Where(f => Is(f, CanRunCode)).Select(f => f.Name)],
            // Ollama can't pull a model in several files, nor use a vision part alone.
            [.. files.Where(f => Is(f, [".gguf"]) && !f.Name.Contains('/') && !Split().IsMatch(f.Name) && !f.Name.Contains("mmproj")).OrderBy(f => f.Size)]);
    }

    /// <summary>Downloads the files into the lab's folder and checks them. Returns the folder.</summary>
    public async Task<string> DownloadAsync(ModelDetails model, IProgress<long>? progress, CancellationToken ct)
    {
        if (model.Gated) throw new ChatProblem($"The owner of {model.Id} asks people to sign in and agree first. Download it from its page instead.");
        if (model.Files.Count == 0) throw new ChatProblem($"{model.Id} has no files the lab can download safely.");
        if (model.Files.FirstOrDefault(f => f.Name.Split('/').Any(part => part is "" or "." or "..") || f.Name.Contains('\\')) is { } odd)
            throw new ChatProblem($"{model.Id} contains a file with a strange name ({odd.Name}), so nothing was downloaded.");
        var folder = "models/" + model.Id.Replace("/", "--");
        var targets = model.Files.Select(f => (File: f, Path: workspace.Resolve($"{folder}/{f.Name}"))).ToList();
        var missing = targets.Where(t => !File.Exists(t.Path) || new FileInfo(t.Path).Length != t.File.Size).ToList();
        if (new DriveInfo(workspace.Root).AvailableFreeSpace is var free && missing.Sum(t => t.File.Size) is var needed && needed > free - 500_000_000)
            throw new ChatProblem($"There isn't enough free space: this needs {Bytes(needed)}, and {Bytes(free)} is free.");

        var done = 0L;
        foreach (var (file, path) in missing)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var part = path + ".part";
            try
            {
                var address = $"https://huggingface.co/{model.Id}/resolve/{model.Revision}/{string.Join('/', file.Name.Split('/').Select(Uri.EscapeDataString))}";
                using (var answer = await http.SendAsync(Source, new(HttpMethod.Get, address), ct))
                await using (var from = await answer.Content.ReadAsStreamAsync(ct))
                await using (var to = File.Create(part))
                {
                    using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                    var buffer = new byte[1 << 20];
                    var size = 0L;
                    int read;
                    while ((read = await from.ReadAsync(buffer, ct)) > 0)
                    {
                        if ((size += read) > file.Size) break;
                        hash.AppendData(buffer, 0, read);
                        await to.WriteAsync(buffer.AsMemory(0, read), ct);
                        progress?.Report(done += read);
                    }
                    if (size != file.Size || file.Sha256 is { } expected && Convert.ToHexStringLower(hash.GetHashAndReset()) != expected)
                        throw new ChatProblem($"{file.Name} doesn't match what Hugging Face lists, so it was thrown away. Try again.");
                }
                File.Move(part, path, overwrite: true);
            }
            catch (Exception error)
            {
                File.Delete(part);
                if (error is HttpRequestException or IOException && error is not ChatProblem) throw new ChatProblem($"The download of {file.Name} stopped: {error.Message}", error);
                throw;
            }
        }
        return folder;
    }

    public static string Bytes(long size) => size switch
    {
        >= 1_000_000_000 => $"{size / 1e9:0.#} GB", >= 1_000_000 => $"{size / 1e6:0} MB", >= 1_000 => $"{size / 1e3:0} kB", _ => $"{size} bytes"
    };

    private static long Number(JsonElement value) => value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number) ? number : 0;
    private static bool IsGated(JsonElement model) => model.At("gated").ValueKind is not (JsonValueKind.False or JsonValueKind.Undefined or JsonValueKind.Null);

    [GeneratedRegex(@"\A[A-Za-z0-9][A-Za-z0-9._-]*(/[A-Za-z0-9][A-Za-z0-9._-]*)?\z")]
    private static partial Regex Repository();

    [GeneratedRegex(@"\A[0-9a-f]{40}\z")]
    private static partial Regex Commit();

    [GeneratedRegex(@"-\d{5}-of-\d{5}\.gguf$", RegexOptions.IgnoreCase)]
    private static partial Regex Split();
}
