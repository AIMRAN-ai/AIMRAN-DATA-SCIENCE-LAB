using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace AIMRAN_Data_Science_Lab.Services.Agent.Chat;

/// <summary>Google's Gemini models.</summary>
public sealed partial class GeminiChat(HttpClient http) : IChatProvider
{
    private const string Address = "https://generativelanguage.googleapis.com/v1beta/";

    public string Id => "gemini";
    public string Name => "Gemini";
    public string? KeyPage => "https://aistudio.google.com/apikey";
    public string? SentTo => "Google";

    private static HttpRequestMessage With(string? key, HttpRequestMessage request)
    {
        request.Headers.TryAddWithoutValidation("x-goog-api-key", key);
        return request;
    }

    public async Task<IReadOnlyList<ChatModel>> ModelsAsync(string? key, CancellationToken ct)
    {
        var models = new List<ChatModel>();
        string? page = null;
        do
        {
            var list = await http.JsonAsync(Name, With(key, new(HttpMethod.Get, $"{Address}models?pageSize=1000{(page is null ? "" : "&pageToken=" + Uri.EscapeDataString(page))}")), ct);
            models.AddRange(from model in list.ListAt("models")
                            let id = model.TextAt("name") ?? ""
                            where ForChat().IsMatch(id) && !ForOtherThings().IsMatch(id)
                                && model.ListAt("supportedGenerationMethods").Any(m => m.GetString() == "generateContent")
                            select new ChatModel(id, model.TextAt("displayName") ?? id["models/".Length..]));
            page = list.TextAt("nextPageToken");
        } while (!string.IsNullOrEmpty(page));
        return models;
    }

    public IChatConversation Start(ChatModel model, string? key, string instructions, IReadOnlyList<LabTool> tools) => new Conversation(this, http, model, key, instructions, tools);

    private sealed class Conversation(GeminiChat gemini, HttpClient http, ChatModel model, string? key, string instructions, IReadOnlyList<LabTool> tools) : IChatConversation
    {
        private readonly List<JsonNode> _contents = [];
        private readonly ChatPictures _pictures = new();
        private readonly HashSet<ChatToolCall> _named = new(ReferenceEqualityComparer.Instance);

        private void Add(string role, JsonArray parts) => _contents.Add(new JsonObject { ["role"] = role, ["parts"] = parts });

        public void Say(string text) => Add("user", [new JsonObject { ["text"] = text }]);

        public void Answer(IReadOnlyList<ChatToolAnswer> answers) => Add("user", new JsonArray([.. answers.Select(a =>
        {
            var said = a.IsError ? "error" : "output";
            var response = new JsonObject { ["name"] = a.Call.Name, ["response"] = new JsonObject { [said] = a.Text } };
            if (_named.Remove(a.Call)) response["id"] = a.Call.Id;
            if (a.Image is not null) _pictures.Add(
                show: () => response["parts"] = new JsonArray(new JsonObject
                {
                    ["inlineData"] = new JsonObject { ["mimeType"] = "image/png", ["data"] = Convert.ToBase64String(a.Image) }
                }),
                hide: () =>
                {
                    response.Remove("parts");
                    response["response"]![said] = a.Text + ChatHttp.Unseen;
                });
            return new JsonObject { ["functionResponse"] = response };
        })]));

        private async Task<HttpResponseMessage> AskAsync(CancellationToken ct)
        {
            var request = ChatHttp.Post($"{Address}{model.Id}:streamGenerateContent?alt=sse", new JsonObject
            {
                ["systemInstruction"] = new JsonObject { ["parts"] = new JsonArray(new JsonObject { ["text"] = instructions }) },
                ["contents"] = new JsonArray([.. _contents.Select(c => c.DeepClone())]),
                ["tools"] = new JsonArray(new JsonObject
                {
                    ["functionDeclarations"] = new JsonArray([.. tools.Select(t => new JsonObject
                    {
                        ["name"] = t.Name, ["description"] = t.Description, ["parametersJsonSchema"] = t.Schema()
                    })])
                })
            });
            try { return await http.SendAsync(gemini.Name, With(key, request), ct); }
            catch (ChatProblem error) when (_pictures.TakeOut(error)) { return await AskAsync(ct); }
        }

        public async Task<ChatReply> ReplyAsync(Action<string> onText, CancellationToken ct)
        {
            using var answer = await AskAsync(ct);
            var parts = new JsonArray();
            var calls = new List<ChatToolCall>();
            string? ended = null;
            await foreach (var chunk in ChatHttp.EventsAsync(answer, gemini.Name, ct))
            {
                if (chunk.TextAt("error", "message") is { } error) throw ChatHttp.Failed(gemini.Name, error);
                if (chunk.TextAt("promptFeedback", "blockReason") is not null) return new([], ChatHttp.Declined);
                foreach (var candidate in chunk.ListAt("candidates").Take(1))
                {
                    foreach (var part in candidate.ListAt("content", "parts"))
                    {
                        parts.Add(JsonNode.Parse(part.GetRawText())); // Whole, with its signature: Gemini checks it when it comes back.
                        if (part.TextAt("text") is { Length: > 0 } text && part.At("thought").ValueKind != JsonValueKind.True) onText(text);
                        if (part.At("functionCall") is not { ValueKind: JsonValueKind.Object } function) continue;
                        var id = function.TextAt("id");
                        var call = new ChatToolCall(id ?? $"call_{Guid.NewGuid():N}", function.TextAt("name") ?? "",
                            function.At("args") is { ValueKind: JsonValueKind.Object } arguments ? arguments.GetRawText() : "{}");
                        if (id is not null) _named.Add(call);
                        calls.Add(call);
                    }
                    ended = candidate.TextAt("finishReason") ?? ended;
                }
            }
            switch (ended)
            {
                case null:
                    throw new ChatProblem(ChatHttp.Lost(gemini.Name));
                case "STOP":
                    if (parts.Count > 0) Add("model", parts);
                    return new(calls);
                case "MAX_TOKENS":
                    return new([], ChatHttp.CutOff);
                case "SAFETY" or "PROHIBITED_CONTENT" or "BLOCKLIST" or "RECITATION" or "SPII":
                    return new([], ChatHttp.Declined);
                default:
                    return new([], $"Gemini stopped before it finished ({ended}). Try again, or ask in another way.");
            }
        }
    }

    [GeneratedRegex("^models/gemini-[a-z0-9.-]+$")]
    private static partial Regex ForChat();

    [GeneratedRegex("image|tts|audio|live|embedding|robotics|computer-use|transcri")]
    private static partial Regex ForOtherThings();
}
