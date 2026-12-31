using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace AIMRAN_Data_Science_Lab.Services.Agent.Chat;

/// <summary>OpenAI's models, through the Responses API. Nothing is stored there for later: each request carries the whole chat.</summary>
public sealed partial class OpenAiChat(HttpClient http) : IChatProvider
{
    private const string Address = "https://api.openai.com/v1/";

    public string Id => "openai";
    public string Name => "OpenAI";
    public string? KeyPage => "https://platform.openai.com/api-keys";
    public string? SentTo => "OpenAI";

    private static HttpRequestMessage With(string? key, HttpRequestMessage request)
    {
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        return request;
    }

    public async Task<IReadOnlyList<ChatModel>> ModelsAsync(string? key, CancellationToken ct)
    {
        var list = await http.JsonAsync(Name, With(key, new(HttpMethod.Get, Address + "models")), ct);
        var today = DateTime.UtcNow.ToString("yyyy-MM-dd");
        var all = list.ListAt("data").Where(m => !(string.CompareOrdinal(m.TextAt("shutdown_date"), today) < 0 && m.TextAt("shutdown_date") is not null))
            .OrderByDescending(m => m.At("created") is { ValueKind: JsonValueKind.Number } created ? created.GetInt64() : 0)
            .Select(m => m.TextAt("id")!).ToList();
        // The list doesn't say what a model is for, only its name does.
        var chat = all.Where(id => ForChat().IsMatch(id) && !ForOtherThings().IsMatch(id)).ToList();
        return [.. chat.Where(id => !chat.Contains(Dated().Replace(id, "")) || !Dated().IsMatch(id)).Select(id => new ChatModel(id, id))];
    }

    public IChatConversation Start(ChatModel model, string? key, string instructions, IReadOnlyList<LabTool> tools) => new Conversation(this, http, model, key, instructions, tools);

    private sealed class Conversation(OpenAiChat openAi, HttpClient http, ChatModel model, string? key, string instructions, IReadOnlyList<LabTool> tools) : IChatConversation
    {
        private readonly List<JsonNode> _input = [];
        private readonly ChatPictures _pictures = new();
        private bool _reasons = true;

        public void Say(string text) => _input.Add(new JsonObject { ["role"] = "user", ["content"] = text });

        public void Answer(IReadOnlyList<ChatToolAnswer> answers)
        {
            foreach (var (call, text, _, image) in answers)
            {
                var answer = new JsonObject { ["type"] = "function_call_output", ["call_id"] = call.Id, ["output"] = text };
                if (image is not null) _pictures.Add(
                    show: () => answer["output"] = new JsonArray(
                        new JsonObject { ["type"] = "input_text", ["text"] = text },
                        new JsonObject { ["type"] = "input_image", ["image_url"] = "data:image/png;base64," + Convert.ToBase64String(image) }),
                    hide: () => answer["output"] = text + ChatHttp.Unseen);
                _input.Add(answer);
            }
        }

        private async Task<HttpResponseMessage> AskAsync(CancellationToken ct)
        {
            var body = new JsonObject
            {
                ["model"] = model.Id,
                ["instructions"] = instructions,
                ["input"] = new JsonArray([.. _input.Select(i => i.DeepClone())]),
                ["tools"] = new JsonArray([.. tools.Select(t => new JsonObject
                {
                    ["type"] = "function", ["name"] = t.Name, ["description"] = t.Description, ["parameters"] = t.Schema(), ["strict"] = false
                })]),
                ["store"] = false,
                ["stream"] = true
            };
            // With nothing stored there, the model's reasoning must come along to be sent back.
            if (_reasons) body["include"] = new JsonArray("reasoning.encrypted_content");
            try { return await http.SendAsync(openAi.Name, With(key, ChatHttp.Post(Address + "responses", body)), ct); }
            catch (ChatProblem error) when (_reasons && error.Message.Contains("Encrypted content is not supported"))
            {
                _reasons = false;
                return await AskAsync(ct);
            }
            catch (ChatProblem error) when (_pictures.TakeOut(error)) { return await AskAsync(ct); }
        }

        public async Task<ChatReply> ReplyAsync(Action<string> onText, CancellationToken ct)
        {
            using var answer = await AskAsync(ct);
            var items = new List<JsonElement>();
            await foreach (var item in ChatHttp.EventsAsync(answer, openAi.Name, ct))
            {
                switch (item.TextAt("type"))
                {
                    case "response.output_text.delta" or "response.refusal.delta":
                        onText(item.TextAt("delta") ?? "");
                        break;
                    case "response.output_item.done":
                        items.Add(item.At("item"));
                        break;
                    case "response.completed":
                        _input.AddRange(items.Select(i => JsonNode.Parse(i.GetRawText())!));
                        return new([.. items.Where(i => i.TextAt("type") == "function_call")
                            .Select(i => new ChatToolCall(i.TextAt("call_id")!, i.TextAt("name")!, i.TextAt("arguments") ?? ""))]);
                    case "response.incomplete":
                        return new([], item.TextAt("response", "incomplete_details", "reason") == "content_filter" ? ChatHttp.Declined : ChatHttp.CutOff);
                    case "response.failed":
                        throw ChatHttp.Failed(openAi.Name, item.TextAt("response", "error", "message") ?? "");
                    case "error":
                        throw ChatHttp.Failed(openAi.Name, item.TextAt("message") ?? item.TextAt("error", "message") ?? "");
                }
            }
            throw new ChatProblem(ChatHttp.Lost(openAi.Name));
        }
    }

    [GeneratedRegex(@"^(gpt-|chatgpt-|o\d)")]
    private static partial Regex ForChat();

    [GeneratedRegex("audio|realtime|live|image|tts|transcribe|translate|whisper|search|instruct|embedding|deep-research|gpt-3")]
    private static partial Regex ForOtherThings();

    [GeneratedRegex(@"-\d{4}-\d{2}-\d{2}$")]
    private static partial Regex Dated();
}
