using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace AIMRAN_Data_Science_Lab.Services.Agent.Chat;

/// <summary>Models that Ollama runs, normally on this computer.</summary>
public sealed class OllamaChat : IChatProvider
{
    private const string Offline = "Ollama isn't running. Start it, or install it from ollama.com, then try again.";
    private const int MostContext = 16_384; // Room for the tools and a normal chat. More needs memory many computers don't have.
    private readonly HttpClient _http;
    private readonly Uri _address;

    public OllamaChat(HttpClient http, string? host)
    {
        _http = http;
        _address = Address(host);
        SentTo = _address.IsLoopback ? null : $"Ollama on {_address.Host}";
    }

    public string Id => "ollama";
    public string Name => "Ollama";
    public string? KeyPage => null;
    public string? SentTo { get; }

    /// <summary>Reads OLLAMA_HOST the way Ollama does. An address that means "every network card" is this computer.</summary>
    private static Uri Address(string? host)
    {
        host = host?.Trim() is { Length: > 0 } given ? given : "127.0.0.1";
        var bare = !host.Contains("://");
        if (!Uri.TryCreate(bare ? "http://" + host : host, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https")) return new("http://127.0.0.1:11434/");
        var address = new UriBuilder(uri) { Path = uri.AbsolutePath.TrimEnd('/') + "/" };
        if (bare && uri.IsDefaultPort && !host.EndsWith(":80")) address.Port = 11434;
        if (IPAddress.TryParse(uri.Host.Trim('[', ']'), out var ip) && (ip.Equals(IPAddress.Any) || ip.Equals(IPAddress.IPv6Any))) address.Host = "127.0.0.1";
        return address.Uri;
    }

    private HttpRequestMessage Post(string path, JsonNode body) => ChatHttp.Post(new Uri(_address, path).ToString(), body);

    public async Task<IReadOnlyList<ChatModel>> ModelsAsync(string? key, CancellationToken ct)
    {
        var tags = await _http.JsonAsync(Name, new(HttpMethod.Get, new Uri(_address, "api/tags")), ct, Offline);
        var found = await Task.WhenAll(tags.ListAt("models").Select(async model =>
        {
            var name = model.TextAt("name")!;
            var about = await _http.JsonAsync(Name, Post("api/show", new JsonObject { ["model"] = name }), ct, Offline);
            var can = about.ListAt("capabilities").Select(c => c.GetString()).ToList();
            if (!can.Contains("tools")) return null;
            var context = about.At("model_info") is { ValueKind: JsonValueKind.Object } info
                ? info.EnumerateObject().Where(p => p.Name.EndsWith(".context_length") && p.Value.ValueKind == JsonValueKind.Number).Select(p => (int?)p.Value.GetInt32()).FirstOrDefault() : null;
            // Ollama can also pass messages on to its own cloud. The person must know.
            var remote = about.TextAt("remote_host") ?? model.TextAt("remote_host") ?? (name.EndsWith("-cloud") || name.EndsWith(":cloud") ? "ollama.com" : null);
            return new ChatModel(name, name, remote is null ? null : $"Ollama's cloud ({(Uri.TryCreate(remote, UriKind.Absolute, out var uri) ? uri.Host : remote)})", context, SeesPictures: can.Contains("vision"));
        }));
        ChatModel[] usable = [.. found.OfType<ChatModel>()];
        return usable.Length > 0 ? usable
            : throw new ChatProblem("Ollama is running, but it has no model that can use tools. Open a terminal and run: ollama pull qwen3");
    }

    /// <summary>Downloads a model into Ollama.</summary>
    /// <param name="progress">How much is done, from 0 to 1, or null while that isn't known.</param>
    public async Task PullAsync(string model, IProgress<double?>? progress, CancellationToken ct)
    {
        using var answer = await _http.SendAsync(Name, Post("api/pull", new JsonObject { ["model"] = model, ["stream"] = true }), ct, Offline);
        var status = "";
        await foreach (var line in ChatHttp.LinesAsync(answer, Name, ct))
        {
            if (line.TextAt("error") is { } error) throw ChatHttp.Failed(Name, error);
            status = line.TextAt("status") ?? status;
            progress?.Report(line.At("total") is { ValueKind: JsonValueKind.Number } total && total.GetDouble() > 0 && line.At("completed") is { ValueKind: JsonValueKind.Number } done
                ? done.GetDouble() / total.GetDouble() : null);
        }
        if (status != "success") throw new ChatProblem($"The connection to {Name} ended before the download was complete. Try again: it goes on where it stopped.");
    }

    public IChatConversation Start(ChatModel model, string? key, string instructions, IReadOnlyList<LabTool> tools) => new Conversation(this, model, instructions, tools);

    private sealed class Conversation(OllamaChat ollama, ChatModel model, string instructions, IReadOnlyList<LabTool> tools) : IChatConversation
    {
        private const int LongestResult = 8_000;
        private readonly List<JsonNode> _messages = [new JsonObject { ["role"] = "system", ["content"] = instructions }];
        private readonly HashSet<ChatToolCall> _named = new(ReferenceEqualityComparer.Instance);

        public void Say(string text) => _messages.Add(new JsonObject { ["role"] = "user", ["content"] = text });

        public void Answer(IReadOnlyList<ChatToolAnswer> answers)
        {
            foreach (var (call, text, _, image) in answers)
            {
                var message = new JsonObject
                {
                    ["role"] = "tool",
                    ["tool_name"] = call.Name,
                    ["content"] = text.Length <= LongestResult ? text : text[..LongestResult] + $"\n[Shortened. The full result has {text.Length:N0} characters. Ask for less at once.]"
                };
                if (image is not null && model.SeesPictures == true) message["images"] = new JsonArray(Convert.ToBase64String(image));
                else if (image is not null) message["content"] += ChatHttp.Unseen;
                if (_named.Remove(call)) message["tool_call_id"] = call.Id;
                _messages.Add(message);
            }
        }

        public async Task<ChatReply> ReplyAsync(Action<string> onText, CancellationToken ct)
        {
            var request = ollama.Post("api/chat", new JsonObject
            {
                ["model"] = model.Id,
                ["messages"] = new JsonArray([.. _messages.Select(m => m.DeepClone())]),
                ["tools"] = new JsonArray([.. tools.Select(t => new JsonObject
                {
                    ["type"] = "function",
                    ["function"] = new JsonObject { ["name"] = t.Name, ["description"] = t.Description, ["parameters"] = t.Schema() }
                })]),
                ["stream"] = true,
                // Without these two, Ollama drops the start of a long chat without a word.
                ["truncate"] = false,
                ["shift"] = false,
                ["options"] = new JsonObject { ["num_ctx"] = Math.Min(model.Context ?? MostContext, MostContext) }
            });
            using var answer = await ollama._http.SendAsync(ollama.Name, request, ct, Offline);
            StringBuilder text = new(), thinking = new();
            var toolCalls = new JsonArray();
            string? ended = null;
            await foreach (var line in ChatHttp.LinesAsync(answer, ollama.Name, ct))
            {
                if (line.TextAt("error") is { } error) throw ChatHttp.Failed(ollama.Name, error);
                if (line.TextAt("message", "content") is { Length: > 0 } part)
                {
                    text.Append(part);
                    onText(part);
                }
                thinking.Append(line.TextAt("message", "thinking"));
                foreach (var call in line.ListAt("message", "tool_calls")) toolCalls.Add(JsonNode.Parse(call.GetRawText()));
                if (line.At("done").ValueKind == JsonValueKind.True) ended = line.TextAt("done_reason") ?? "stop";
            }
            if (ended is null) throw new ChatProblem(ChatHttp.Lost(ollama.Name));
            if (ended == "length" && toolCalls.Count > 0) return new([], ChatHttp.CutOff);

            var message = new JsonObject { ["role"] = "assistant", ["content"] = text.ToString() };
            if (thinking.Length > 0) message["thinking"] = thinking.ToString();
            var calls = new List<ChatToolCall>();
            foreach (var node in toolCalls)
            {
                var id = (string?)node!["id"];
                var call = new ChatToolCall(id ?? $"call_{Guid.NewGuid():N}", (string?)node["function"]?["name"] ?? "", node["function"]?["arguments"]?.ToJsonString() ?? "{}");
                if (id is not null) _named.Add(call);
                calls.Add(call);
            }
            if (calls.Count > 0) message["tool_calls"] = toolCalls;
            _messages.Add(message);
            return new(calls, ended == "length" ? ChatHttp.CutOff : null);
        }
    }
}
