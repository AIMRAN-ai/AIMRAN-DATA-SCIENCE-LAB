using System.Text.Json;
using Anthropic;
using Anthropic.Exceptions;
using Anthropic.Helpers;
using Anthropic.Models.Messages;

namespace AIMRAN_Data_Science_Lab.Services.Agent.Chat;

/// <summary>Anthropic's Claude models, through Anthropic's own library.</summary>
public sealed class ClaudeChat(HttpClient http) : IChatProvider
{
    private const int MostOutput = 32_000;

    public string Id => "claude";
    public string Name => "Claude";
    public string? KeyPage => "https://platform.claude.com/settings/keys";
    public string? SentTo => "Anthropic";

    // The address and sign-in are given in full, so that settings meant for other programs on this computer don't apply here.
    private AnthropicClient Client(string? key) => new() { ApiKey = key, BaseUrl = "https://api.anthropic.com", HttpClient = http };

    public async Task<IReadOnlyList<ChatModel>> ModelsAsync(string? key, CancellationToken ct)
    {
        using var patience = CancellationTokenSource.CreateLinkedTokenSource(ct);
        patience.CancelAfter(TimeSpan.FromSeconds(30));
        try
        {
            var models = new List<ChatModel>();
            var page = await Client(key).Models.List(cancellationToken: patience.Token);
            await foreach (var model in page.Paginate(patience.Token))
                models.Add(new(model.ID, model.DisplayName, null, (int?)model.MaxInputTokens, (int?)model.MaxTokens, model.Capabilities?.ImageInput.Supported));
            return models;
        }
        catch (Exception error) when (Problem(error, ct) is { } problem) { throw problem; }
    }

    /// <summary>What the person should read about this error. Null when it is a stop or a mistake in the lab.</summary>
    private ChatProblem? Problem(Exception error, CancellationToken ct, string? unreadable = null) => error switch
    {
        _ when ct.IsCancellationRequested => null,
        AnthropicApiException refused => ChatHttp.Refused(Name, (int)refused.StatusCode, refused.ApiMessage ?? ""),
        AnthropicSseException failed => ChatHttp.Failed(Name, failed.ApiMessage ?? ""),
        OperationCanceledException => new($"{Name} didn't answer in time.", error),
        AnthropicIOException or HttpRequestException or IOException => new($"Couldn't reach {Name}. Check the internet connection. ({(error.InnerException ?? error).Message})", error),
        AnthropicException => new(unreadable ?? $"{Name} sent an answer the lab can't read.", error),
        _ => null
    };

    public IChatConversation Start(ChatModel model, string? key, string instructions, IReadOnlyList<LabTool> tools) => new Conversation(this, model, key, instructions, tools);

    private sealed class Conversation(ClaudeChat claude, ChatModel model, string? key, string instructions, IReadOnlyList<LabTool> tools) : IChatConversation
    {
        private readonly AnthropicClient _client = claude.Client(key);
        private readonly List<MessageParam> _messages = [];
        private readonly List<ToolUnion> _tools = [.. tools.Select(t => new ToolUnion(new Tool
        {
            Name = t.Name,
            Description = t.Description,
            InputSchema = InputSchema.FromRawUnchecked(JsonSerializer.SerializeToElement(t.Schema()).EnumerateObject().ToDictionary(p => p.Name, p => p.Value))
        }))];

        public void Say(string text) => _messages.Add(new UserMessageParam { Content = text });

        public void Answer(IReadOnlyList<ChatToolAnswer> answers)
        {
            List<ContentBlockParam> results = [.. answers.Select(a => new ToolResultBlockParam { ToolUseID = a.Call.Id, Content = Content(a), IsError = a.IsError })];
            _messages.Add(new UserMessageParam { Content = results });
        }

        private ToolResultBlockParamContent Content(ChatToolAnswer answer)
        {
            if (answer.Image is not { } image) return answer.Text;
            if (model.SeesPictures == false) return answer.Text + ChatHttp.Unseen;
            var picture = new Base64ImageSource { Data = Convert.ToBase64String(image), MediaType = MediaType.ImagePng };
            return new List<Block> { new TextBlockParam { Text = answer.Text }, new ImageBlockParam { Source = picture } };
        }

        public async Task<ChatReply> ReplyAsync(Action<string> onText, CancellationToken ct)
        {
            var reply = new MessageContentAggregator();
            string? stopped = null;
            var complete = false;
            try
            {
                var request = new MessageCreateParams
                {
                    Model = model.Id,
                    MaxTokens = Math.Min(model.MostOutput ?? 8_192, MostOutput),
                    System = instructions,
                    Tools = _tools,
                    Messages = [.. _messages],
                    CacheControl = new CacheControlEphemeral()
                };
                await foreach (var item in _client.Messages.CreateStreaming(request, ct).CollectAsync(reply))
                {
                    if (item.TryPickContentBlockDelta(out var delta) && delta.Delta.TryPickText(out var text)) onText(text.Text);
                    else if (item.TryPickDelta(out var end)) stopped = end.Delta.StopReason?.Raw() ?? stopped;
                    else if (item.TryPickStop(out _)) complete = true;
                }
            }
            catch (Exception error) when (claude.Problem(error, ct, ChatHttp.Lost(claude.Name)) is { } problem) { throw problem; }
            ct.ThrowIfCancellationRequested();
            if (!complete) throw new ChatProblem(ChatHttp.Lost(claude.Name));

            switch (stopped)
            {
                case "end_turn" or "tool_use" or "stop_sequence":
                    var message = reply.Message();
                    // Sent back exactly as it came: Claude checks its own thinking.
                    if (message.Content.Count > 0)
                        _messages.Add(new AssistantMessageParam { Content = message.Content.Select(b => new ContentBlockParam(b.Json)).ToList() });
                    var calls = new List<ChatToolCall>();
                    foreach (var block in message.Content)
                        if (block.TryPickToolUse(out var use)) calls.Add(new(use.ID, use.Name, JsonSerializer.Serialize(use.Input)));
                    return new(calls);
                case "max_tokens":
                    return new([], ChatHttp.CutOff);
                case "refusal":
                    return new([], ChatHttp.Declined);
                case "model_context_window_exceeded":
                    return new([], ChatHttp.TooMuch);
                default:
                    return new([], $"Claude stopped before it finished ({stopped}). Try again, or ask in another way.");
            }
        }
    }
}
