using System.Net;
using System.Text;
using System.Text.Json;
using AIMRAN_Data_Science_Lab.Models.Auth;
using AIMRAN_Data_Science_Lab.Services.Agent;
using AIMRAN_Data_Science_Lab.Services.Agent.Chat;

namespace AimranDataScienceLab.Shared.Tests;

/// <summary>What goes over the wire to each provider, and what comes back.</summary>
public sealed class ChatProviderTests
{
    private readonly FakeWeb _web = new();
    private readonly StringBuilder _written = new();
    private static readonly LabTool Profile = new("dataset_profile", "Profile", "Counts what is in a dataset.",
        [new("dataset", ToolType.Text, "Its name.", Required: true)], AimranPermission.ViewDatasets, ToolRisk.Free, (_, _) => throw new NotSupportedException());

    private Task<ChatReply> Reply(IChatConversation chat) => chat.ReplyAsync(t => _written.Append(t), default);

    private async Task<string> ProblemAsync(Func<Task> action) => (await Assert.ThrowsAsync<ChatProblem>(action)).Message;

    private static readonly byte[] Picture = [1, 2, 3];
    private const string Picture64 = "AQID", Blind = "can't see the picture";

    /// <summary>Asks for a chart, answers with a picture, and returns the request that carried it.</summary>
    private async Task<JsonElement> ShowPictureAsync(IChatConversation chat, bool failed = false)
    {
        chat.Say("Draw sales");
        chat.Answer([new(Assert.Single((await Reply(chat)).Calls), "Saved", failed, Picture)]);
        await Reply(chat);
        return _web.Requests[^1].Body;
    }

    // ── Ollama ───────────────────────────────────────────────────────

    private OllamaChat Ollama(string? host = null) => new(_web.Client(), host);
    private IChatConversation OllamaStart(int? context = 131072) => Ollama().Start(new("qwen3:8b", "qwen3:8b", null, context), null, "Be brief.", [Profile]);

    [Fact]
    public async Task Ollama_offers_only_models_that_can_use_tools()
    {
        _web.On("/api/tags", """{"models":[{"name":"qwen3:8b"},{"name":"tiny:1b"},{"name":"qwen3-vl:2b"},{"name":"gpt-oss:120b-cloud","remote_host":"https://ollama.com:443"}]}""");
        _web.On("/api/show", body => body.GetProperty("model").GetString() switch
        {
            "qwen3:8b" => """{"capabilities":["completion","tools"],"model_info":{"qwen3.context_length":40960}}""",
            "tiny:1b" => """{"capabilities":["completion"],"model_info":{}}""",
            "qwen3-vl:2b" => """{"capabilities":["completion","vision","tools"]}""",
            _ => """{"capabilities":["completion","tools"],"remote_host":"https://ollama.com:443"}"""
        });
        var models = await Ollama().ModelsAsync(null, default);
        Assert.Equal(["qwen3:8b", "qwen3-vl:2b", "gpt-oss:120b-cloud"], models.Select(m => m.Id));
        Assert.Equal((null, 40960), (models[0].SentTo, models[0].Context));
        Assert.Contains("ollama.com", models[2].SentTo);
        Assert.Equal([false, true, false], models.Select(m => m.SeesPictures));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Ollama_shows_pictures_only_to_models_that_see(bool sees)
    {
        _web.On("/api/chat", """{"message":{"content":"","tool_calls":[{"function":{"name":"dataset_profile","arguments":{}}}]},"done":true,"done_reason":"stop"}""",
            """{"message":{"content":"ok"},"done":true,"done_reason":"stop"}""");
        var answer = (await ShowPictureAsync(Ollama().Start(new("m", "m", SeesPictures: sees), null, "Be brief.", [Profile]))).GetProperty("messages")[3];
        Assert.Equal(sees ? Picture64 : null, answer.TryGetProperty("images", out var images) ? images[0].GetString() : null);
        Assert.Equal(!sees, answer.GetProperty("content").GetString()!.Contains(Blind));
    }

    [Fact]
    public async Task Ollama_without_a_usable_model_says_what_to_run()
    {
        _web.On("/api/tags", """{"models":[]}""");
        Assert.Contains("ollama pull", await ProblemAsync(() => Ollama().ModelsAsync(null, default)));
    }

    [Theory]
    [InlineData(null, "http://127.0.0.1:11434/", null)]
    [InlineData("0.0.0.0", "http://127.0.0.1:11434/", null)]
    [InlineData("localhost:9000", "http://localhost:9000/", null)]
    [InlineData("http://192.168.1.5:11434", "http://192.168.1.5:11434/", "192.168.1.5")]
    [InlineData("gpu-box", "http://gpu-box:11434/", "gpu-box")]
    public async Task Ollama_on_another_computer_is_not_called_local(string? host, string address, string? sentTo)
    {
        _web.On("/api/tags", """{"models":[]}""");
        var ollama = Ollama(host);
        await Assert.ThrowsAsync<ChatProblem>(() => ollama.ModelsAsync(null, default));
        Assert.StartsWith(address, _web.Requests[0].Address);
        if (sentTo is null) Assert.Null(ollama.SentTo); else Assert.Contains(sentTo, ollama.SentTo);
    }

    [Fact]
    public async Task Ollama_tool_round_trip()
    {
        _web.On("/api/chat",
            """
            {"message":{"role":"assistant","content":"","thinking":"hm"},"done":false}
            {"message":{"role":"assistant","content":"Let me look."},"done":false}
            {"message":{"role":"assistant","content":"","tool_calls":[{"id":"call_7","function":{"index":0,"name":"dataset_profile","arguments":{"dataset":"sales"}}}]},"done":false}
            {"message":{"role":"assistant","content":""},"done":true,"done_reason":"stop"}
            """,
            """{"message":{"role":"assistant","content":"12 rows."},"done":true,"done_reason":"stop"}""");
        var chat = OllamaStart();
        chat.Say("Look at sales");
        var call = Assert.Single((await Reply(chat)).Calls);
        Assert.Equal(("dataset_profile", """{"dataset":"sales"}"""), (call.Name, call.Arguments));
        chat.Answer([new(call, "12 rows", false)]);
        Assert.Empty((await Reply(chat)).Calls);
        Assert.Equal("Let me look.12 rows.", _written.ToString());

        var sent = _web.Requests[1].Body;
        Assert.False(sent.GetProperty("truncate").GetBoolean());
        Assert.False(sent.GetProperty("shift").GetBoolean());
        Assert.Equal(16384, sent.GetProperty("options").GetProperty("num_ctx").GetInt32());
        Assert.Equal("dataset_profile", sent.GetProperty("tools")[0].GetProperty("function").GetProperty("name").GetString());
        var messages = sent.GetProperty("messages");
        Assert.Equal(["system", "user", "assistant", "tool"], messages.EnumerateArray().Select(m => m.GetProperty("role").GetString()));
        Assert.Equal("hm", messages[2].GetProperty("thinking").GetString());
        Assert.Equal("call_7", messages[2].GetProperty("tool_calls")[0].GetProperty("id").GetString());
        Assert.Equal(("dataset_profile", "call_7", "12 rows"),
            (messages[3].GetProperty("tool_name").GetString(), messages[3].GetProperty("tool_call_id").GetString(), messages[3].GetProperty("content").GetString()));
    }

    [Fact]
    public async Task Ollama_gets_long_results_shortened()
    {
        _web.On("/api/chat", """{"message":{"content":"","tool_calls":[{"function":{"name":"dataset_profile","arguments":{}}}]},"done":true,"done_reason":"stop"}""",
            """{"message":{"content":"ok"},"done":true,"done_reason":"stop"}""");
        var chat = OllamaStart();
        chat.Say("x");
        var call = Assert.Single((await Reply(chat)).Calls);
        chat.Answer([new(call, new string('a', 50_000), false)]);
        await Reply(chat);
        var text = _web.Requests[1].Body.GetProperty("messages")[3].GetProperty("content").GetString()!;
        Assert.InRange(text.Length, 7_000, 9_000);
        Assert.Contains("50,000", text);
    }

    [Theory]
    [InlineData("""{"message":{"content":"Hal"},"done":false}""", "ended")]
    [InlineData("""{"message":{"content":"Hal"},"done":true,"done_reason":"length"}""", "too long")]
    [InlineData("""{"error":"the input length exceeds the context length"}""", "new chat")]
    [InlineData("""{"error":"model runner has unexpectedly stopped"}""", "unexpectedly stopped")]
    public async Task Ollama_reply_that_did_not_finish_is_a_problem(string stream, string says)
    {
        _web.On("/api/chat", stream);
        var chat = OllamaStart();
        chat.Say("x");
        string problem;
        try { problem = (await Reply(chat)).Problem!; } catch (ChatProblem error) { problem = error.Message; }
        Assert.Contains(says, problem);
    }

    [Fact]
    public async Task Ollama_that_is_not_running_says_so()
    {
        _web.Offline = true;
        Assert.Contains("isn't running", await ProblemAsync(() => Ollama().ModelsAsync(null, default)));
    }

    // ── OpenAI ───────────────────────────────────────────────────────

    private OpenAiChat OpenAi => new(_web.Client());
    private IChatConversation OpenAiStart() => OpenAi.Start(new("gpt-x", "gpt-x"), "sk-1", "Be brief.", [Profile]);
    private static string Sse(params string[] events) => string.Concat(events.Select(e => $"event: {JsonDocument.Parse(e).RootElement.GetProperty("type").GetString()}\ndata: {e}\n\n"));

    [Fact]
    public async Task OpenAi_lists_chat_models_newest_first()
    {
        _web.On("/v1/models", """
            {"data":[{"id":"gpt-5.1","created":10},{"id":"gpt-9","created":30},{"id":"gpt-9-2026-01-02","created":31},{"id":"o4-mini","created":5},
            {"id":"gpt-9-audio","created":40},{"id":"text-embedding-3","created":50},{"id":"gpt-image-2","created":60},{"id":"whisper-1","created":1},{"id":"gpt-4-old","created":4,"shutdown_date":"2024-01-01"}]}
            """);
        Assert.Equal(["gpt-9", "gpt-5.1", "o4-mini"], (await OpenAi.ModelsAsync("sk-1", default)).Select(m => m.Id));
        Assert.Equal("Bearer sk-1", _web.Requests[0].Headers["Authorization"]);
    }

    [Fact]
    public async Task OpenAi_tool_round_trip_keeps_items_unchanged()
    {
        const string reasoning = """{"id":"rs_1","type":"reasoning","summary":[],"encrypted_content":"gAAA+/="}""";
        const string callItem = """{"id":"fc_1","type":"function_call","call_id":"call_1","name":"dataset_profile","arguments":"{\"dataset\":\"sales\"}","status":"completed"}""";
        _web.On("/v1/responses",
            Sse("""{"type":"response.output_text.delta","delta":"Let me look."}""",
                $$"""{"type":"response.output_item.done","item":{{reasoning}}}""",
                $$"""{"type":"response.output_item.done","item":{{callItem}}}""",
                """{"type":"response.completed","response":{"status":"completed"}}"""),
            Sse("""{"type":"response.output_text.delta","delta":"12 rows."}""", """{"type":"response.completed","response":{"status":"completed"}}"""));
        var chat = OpenAiStart();
        chat.Say("Look at sales");
        var call = Assert.Single((await Reply(chat)).Calls);
        Assert.Equal(new ChatToolCall("call_1", "dataset_profile", """{"dataset":"sales"}"""), call);
        chat.Answer([new(call, "12 rows", false)]);
        await Reply(chat);
        Assert.Equal("Let me look.12 rows.", _written.ToString());

        var sent = _web.Requests[1].Body;
        Assert.False(sent.GetProperty("store").GetBoolean());
        Assert.Equal("reasoning.encrypted_content", sent.GetProperty("include")[0].GetString());
        Assert.False(sent.GetProperty("tools")[0].GetProperty("strict").GetBoolean());
        var input = sent.GetProperty("input");
        Assert.Equal(4, input.GetArrayLength());
        Assert.True(JsonElement.DeepEquals(JsonDocument.Parse(reasoning).RootElement, input[1]));
        Assert.True(JsonElement.DeepEquals(JsonDocument.Parse(callItem).RootElement, input[2]));
        Assert.Equal(("function_call_output", "call_1", "12 rows"),
            (input[3].GetProperty("type").GetString(), input[3].GetProperty("call_id").GetString(), input[3].GetProperty("output").GetString()));
    }

    [Fact]
    public async Task OpenAi_model_without_reasoning_still_works()
    {
        _web.Then("/v1/responses", HttpStatusCode.BadRequest, """{"error":{"message":"Encrypted content is not supported with this model."}}""");
        _web.On("/v1/responses", Sse("""{"type":"response.output_text.delta","delta":"Hi"}""", """{"type":"response.completed","response":{}}"""));
        var chat = OpenAiStart();
        chat.Say("x");
        await Reply(chat);
        Assert.Equal("Hi", _written.ToString());
        Assert.False(_web.Requests[1].Body.TryGetProperty("include", out _));
    }

    private static readonly string OpenAiCall = Sse("""{"type":"response.output_item.done","item":{"type":"function_call","call_id":"c","name":"dataset_profile","arguments":"{}"}}""",
        """{"type":"response.completed","response":{}}""");
    private static readonly string OpenAiDone = Sse("""{"type":"response.completed","response":{}}""");

    [Fact]
    public async Task OpenAi_gets_the_picture()
    {
        _web.On("/v1/responses", OpenAiCall, OpenAiDone);
        var output = (await ShowPictureAsync(OpenAiStart())).GetProperty("input")[2].GetProperty("output");
        Assert.Equal(("input_text", "Saved"), (output[0].GetProperty("type").GetString(), output[0].GetProperty("text").GetString()));
        Assert.Equal(("input_image", "data:image/png;base64," + Picture64), (output[1].GetProperty("type").GetString(), output[1].GetProperty("image_url").GetString()));
    }

    [Fact]
    public async Task OpenAi_model_that_refuses_pictures_goes_on_without_them()
    {
        _web.Then("/v1/responses", HttpStatusCode.OK, OpenAiCall);
        _web.Then("/v1/responses", HttpStatusCode.BadRequest, """{"error":{"message":"image_url is only supported by certain models."}}""");
        _web.On("/v1/responses", OpenAiDone, OpenAiCall, OpenAiDone);
        var chat = OpenAiStart();
        var output = (await ShowPictureAsync(chat)).GetProperty("input")[2].GetProperty("output").GetString();
        Assert.StartsWith("Saved", output);
        Assert.Contains(Blind, output);

        var asked = _web.Requests.Count;
        await ShowPictureAsync(chat);
        Assert.Equal(asked + 2, _web.Requests.Count); // It isn't shown a picture again.
    }

    [Fact]
    public async Task OpenAi_refusal_that_pictures_did_not_cause_is_shown()
    {
        _web.Then("/v1/responses", HttpStatusCode.OK, OpenAiCall);
        _web.Then("/v1/responses", HttpStatusCode.BadRequest, """{"error":{"message":"Bad tool."}}""");
        _web.Then("/v1/responses", HttpStatusCode.BadRequest, """{"error":{"message":"Bad tool."}}""");
        Assert.Contains("Bad tool.", await ProblemAsync(() => ShowPictureAsync(OpenAiStart())));
        Assert.Equal(3, _web.Requests.Count);
    }

    [Fact]
    public async Task OpenAi_cut_off_reply_drops_its_calls()
    {
        _web.On("/v1/responses",
            Sse("""{"type":"response.output_item.done","item":{"type":"function_call","call_id":"c","name":"dataset_profile","arguments":"{"}}""",
                """{"type":"response.incomplete","response":{"incomplete_details":{"reason":"max_output_tokens"}}}"""),
            Sse("""{"type":"response.completed","response":{}}"""));
        var chat = OpenAiStart();
        chat.Say("x");
        var reply = await Reply(chat);
        Assert.Contains("too long", reply.Problem);
        Assert.Empty(reply.Calls);
        await Reply(chat);
        Assert.Equal(1, _web.Requests[1].Body.GetProperty("input").GetArrayLength());
    }

    [Theory]
    [InlineData("""{"type":"response.failed","response":{"error":{"message":"The server had an error."}}}""", "The server had an error.")]
    [InlineData("""{"type":"error","message":"Overloaded"}""", "Overloaded")]
    [InlineData("""{"type":"response.output_text.delta","delta":"Hal"}""", "ended")]
    public async Task OpenAi_failure_in_the_stream_is_shown(string item, string says)
    {
        _web.On("/v1/responses", Sse(item));
        var chat = OpenAiStart();
        chat.Say("x");
        Assert.Contains(says, await ProblemAsync(() => Reply(chat)));
    }

    [Theory]
    [InlineData(401, "Incorrect API key provided: sk-1abc", "didn't accept the key")]
    [InlineData(429, "You exceeded your current quota", "exceeded your current quota")]
    [InlineData(404, "The model gpt-x does not exist", "does not exist")]
    [InlineData(503, "", "503")]
    [InlineData(302, "", "302")]
    public async Task Refused_request_says_what_is_wrong(int status, string message, string says)
    {
        _web.Then("/v1/responses", (HttpStatusCode)status, JsonSerializer.Serialize(new { error = new { message } }));
        var chat = OpenAiStart();
        chat.Say("x");
        var problem = await ProblemAsync(() => Reply(chat));
        Assert.Contains(says, problem);
        Assert.Contains("OpenAI", problem);
        Assert.DoesNotContain("sk-1", problem);
    }

    [Fact]
    public async Task Key_is_not_sent_on_after_a_redirect()
    {
        using var listener = new HttpListener();
        var port = new Random().Next(20000, 40000);
        listener.Prefixes.Add($"http://127.0.0.1:{port}/");
        listener.Start();
        var served = 0;
        _ = Task.Run(async () =>
        {
            while (true)
            {
                var context = await listener.GetContextAsync();
                served++;
                context.Response.StatusCode = 302;
                context.Response.RedirectLocation = $"http://127.0.0.1:{port}/elsewhere";
                context.Response.Close();
            }
        });
        using var http = ChatHttp.Client();
        using var answer = await http.GetAsync($"http://127.0.0.1:{port}/");
        Assert.Equal(HttpStatusCode.Found, answer.StatusCode);
        Assert.Equal(1, served);
    }

    // ── Gemini ───────────────────────────────────────────────────────

    private GeminiChat Gemini => new(_web.Client());
    private IChatConversation GeminiStart() => Gemini.Start(new("models/gemini-x", "Gemini X"), "g-1", "Be brief.", [Profile]);
    private static string Data(params string[] chunks) => string.Concat(chunks.Select(c => $"data: {c}\r\n\r\n"));

    [Fact]
    public async Task Gemini_lists_chat_models()
    {
        _web.On("/v1beta/models", """
            {"models":[{"name":"models/gemini-x","displayName":"Gemini X","inputTokenLimit":1000,"supportedGenerationMethods":["generateContent"]},
            {"name":"models/gemini-x-tts","displayName":"T","supportedGenerationMethods":["generateContent"]},
            {"name":"models/embedding-1","displayName":"E","supportedGenerationMethods":["embedContent"]}],"nextPageToken":"p2"}
            """, """{"models":[{"name":"models/gemini-y","displayName":"Gemini Y","supportedGenerationMethods":["generateContent"]}]}""");
        Assert.Equal(["models/gemini-x", "models/gemini-y"], (await Gemini.ModelsAsync("g-1", default)).Select(m => m.Id));
        Assert.Equal("g-1", _web.Requests[0].Headers["x-goog-api-key"]);
        Assert.DoesNotContain("g-1", _web.Requests[0].Address);
        Assert.Contains("pageToken=p2", _web.Requests[1].Address);
    }

    [Fact]
    public async Task Gemini_tool_round_trip_keeps_signatures()
    {
        const string callPart = """{"functionCall":{"id":"f1","name":"dataset_profile","args":{"dataset":"sales"}},"thoughtSignature":"AbC+/="}""";
        _web.On("/v1beta/models/gemini-x:streamGenerateContent",
            Data("""{"candidates":[{"content":{"role":"model","parts":[{"text":"hidden","thought":true},{"text":"Let me look."}]}}]}""",
                $$"""{"candidates":[{"content":{"role":"model","parts":[{{callPart}}]},"finishReason":"STOP"}]}"""),
            Data("""{"candidates":[{"content":{"role":"model","parts":[{"text":"12 rows."}]},"finishReason":"STOP"}]}"""));
        var chat = GeminiStart();
        chat.Say("Look at sales");
        var call = Assert.Single((await Reply(chat)).Calls);
        Assert.Equal(("dataset_profile", """{"dataset":"sales"}"""), (call.Name, call.Arguments));
        chat.Answer([new(call, "No such dataset", true)]);
        await Reply(chat);
        Assert.Equal("Let me look.12 rows.", _written.ToString());

        var sent = _web.Requests[1].Body;
        Assert.EndsWith("alt=sse", _web.Requests[1].Address);
        Assert.Equal("object", sent.GetProperty("tools")[0].GetProperty("functionDeclarations")[0].GetProperty("parametersJsonSchema").GetProperty("type").GetString());
        var contents = sent.GetProperty("contents");
        Assert.Equal(["user", "model", "user"], contents.EnumerateArray().Select(c => c.GetProperty("role").GetString()));
        Assert.True(JsonElement.DeepEquals(JsonDocument.Parse(callPart).RootElement, contents[1].GetProperty("parts")[2]));
        var answer = contents[2].GetProperty("parts")[0].GetProperty("functionResponse");
        Assert.Equal(("f1", "dataset_profile", "No such dataset"),
            (answer.GetProperty("id").GetString(), answer.GetProperty("name").GetString(), answer.GetProperty("response").GetProperty("error").GetString()));
    }

    [Theory]
    [InlineData(false, "output")]
    [InlineData(true, "error")]
    public async Task Gemini_gets_the_picture_and_goes_on_without_it_when_refused(bool failed, string result)
    {
        const string path = "/v1beta/models/gemini-x:streamGenerateContent";
        var call = Data("""{"candidates":[{"content":{"parts":[{"functionCall":{"name":"dataset_profile","args":{}}}]},"finishReason":"STOP"}]}""");
        _web.Then(path, HttpStatusCode.OK, call);
        _web.Then(path, HttpStatusCode.BadRequest, """{"error":{"message":"Not supported for this model."}}""");
        _web.On(path, Data("""{"candidates":[{"content":{"parts":[{"text":"ok"}]},"finishReason":"STOP"}]}"""));
        var last = await ShowPictureAsync(GeminiStart(), failed);
        JsonElement Answer(JsonElement request) => request.GetProperty("contents")[2].GetProperty("parts")[0].GetProperty("functionResponse");

        var shown = Answer(_web.Requests[1].Body);
        Assert.Equal("Saved", shown.GetProperty("response").GetProperty(result).GetString());
        var picture = shown.GetProperty("parts")[0].GetProperty("inlineData");
        Assert.Equal(("image/png", Picture64), (picture.GetProperty("mimeType").GetString(), picture.GetProperty("data").GetString()));

        Assert.False(Answer(last).TryGetProperty("parts", out _));
        var told = Assert.Single(Answer(last).GetProperty("response").EnumerateObject());
        Assert.Equal(result, told.Name);
        Assert.Contains(Blind, told.Value.GetString());
    }

    [Theory]
    [InlineData("""{"promptFeedback":{"blockReason":"SAFETY"}}""", "declined")]
    [InlineData("""{"candidates":[{"finishReason":"MAX_TOKENS"}]}""", "too long")]
    [InlineData("""{"candidates":[{"finishReason":"SAFETY"}]}""", "declined")]
    [InlineData("""{"candidates":[{"finishReason":"MALFORMED_FUNCTION_CALL"}]}""", "MALFORMED_FUNCTION_CALL")]
    [InlineData("""{"candidates":[{"content":{"parts":[{"text":"Hal"}]}}]}""", "ended")]
    public async Task Gemini_reply_that_did_not_finish_is_a_problem(string chunk, string says)
    {
        _web.On("/v1beta/models/gemini-x:streamGenerateContent", Data(chunk));
        var chat = GeminiStart();
        chat.Say("x");
        string problem;
        try { problem = (await Reply(chat)).Problem!; } catch (ChatProblem error) { problem = error.Message; }
        Assert.Contains(says, problem);
    }

    [Fact]
    public async Task Gemini_wrong_key_says_so()
    {
        _web.Then("/v1beta/models", HttpStatusCode.BadRequest, """{"error":{"code":400,"message":"API key not valid. Please pass a valid API key.","status":"INVALID_ARGUMENT"}}""");
        Assert.Contains("didn't accept the key", await ProblemAsync(() => Gemini.ModelsAsync("bad", default)));
    }

    // ── Claude ───────────────────────────────────────────────────────

    private ClaudeChat Claude => new(_web.Client());
    private IChatConversation ClaudeStart() => Claude.Start(new("claude-x", "Claude X", null, 1_000_000, 128_000), "sk-ant-1", "Be brief.", [Profile]);

    private static string ClaudeReply(string stop, params string[] blocks) => Sse([
        """{"type":"message_start","message":{"id":"msg_1","type":"message","role":"assistant","model":"claude-x","content":[],"stop_reason":null,"stop_sequence":null,"usage":{"input_tokens":1,"output_tokens":1}}}""",
        .. blocks,
        $$$"""{"type":"message_delta","delta":{"stop_reason":"{{{stop}}}","stop_sequence":null},"usage":{"output_tokens":9}}""",
        """{"type":"message_stop"}"""]);

    private static string[] Block(int index, string start, params string[] deltas) => [
        $$"""{"type":"content_block_start","index":{{index}},"content_block":{{start}}}""",
        .. deltas.Select(d => $$"""{"type":"content_block_delta","index":{{index}},"delta":{{d}}}"""),
        $$"""{"type":"content_block_stop","index":{{index}}}"""];

    [Fact]
    public async Task Claude_lists_its_models()
    {
        _web.On("/v1/models", """
            {"data":[{"type":"model","id":"claude-x","display_name":"Claude X","created_at":"2026-01-01T00:00:00Z","max_input_tokens":1000000,"max_tokens":128000}],"has_more":false,"first_id":"claude-x","last_id":"claude-x"}
            """);
        Assert.Equal(new ChatModel("claude-x", "Claude X", null, 1_000_000, 128_000), Assert.Single(await Claude.ModelsAsync("sk-ant-1", default)));
        Assert.Equal("Bearer sk-ant-1", _web.Requests[0].Headers["Authorization"]);
        Assert.StartsWith("https://api.anthropic.com/", _web.Requests[0].Address);
    }

    [Theory]
    [InlineData("true", true)]
    [InlineData("false", false)]
    public async Task Claude_says_which_models_see(string supported, bool sees)
    {
        _web.On("/v1/models", """
            {"data":[{"type":"model","id":"claude-x","display_name":"Claude X","created_at":"2026-01-01T00:00:00Z","max_input_tokens":1,"max_tokens":1,"capabilities":{"image_input":{"supported":SUPPORTED}}}],"has_more":false}
            """.Replace("SUPPORTED", supported));
        Assert.Equal(sees, Assert.Single(await Claude.ModelsAsync("sk-ant-1", default)).SeesPictures);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(false)]
    public async Task Claude_gets_the_picture_unless_the_model_cannot_see(bool? sees)
    {
        _web.On("/v1/messages",
            ClaudeReply("tool_use", Block(0, """{"type":"tool_use","id":"toolu_1","name":"dataset_profile","input":{}}""")),
            ClaudeReply("end_turn", Block(0, """{"type":"text","text":""}""", """{"type":"text_delta","text":"ok"}""")));
        var content = (await ShowPictureAsync(Claude.Start(new("claude-x", "Claude X", SeesPictures: sees), "sk-ant-1", "Be brief.", [Profile])))
            .GetProperty("messages")[2].GetProperty("content")[0].GetProperty("content");
        if (sees == false) { Assert.Contains(Blind, content.ToString()); return; }
        Assert.Equal(("text", "Saved"), (content[0].GetProperty("type").GetString(), content[0].GetProperty("text").GetString()));
        var source = content[1].GetProperty("source");
        Assert.Equal(("image", "base64", "image/png", Picture64), (content[1].GetProperty("type").GetString(), source.GetProperty("type").GetString(),
            source.GetProperty("media_type").GetString(), source.GetProperty("data").GetString()));
    }

    [Fact]
    public async Task Claude_tool_round_trip_keeps_its_thinking()
    {
        _web.On("/v1/messages",
            ClaudeReply("tool_use", [
                .. Block(0, """{"type":"thinking","thinking":"","signature":""}""", """{"type":"signature_delta","signature":"Sig+/="}"""),
                .. Block(1, """{"type":"text","text":""}""", """{"type":"text_delta","text":"Let me "}""", """{"type":"text_delta","text":"look."}"""),
                .. Block(2, """{"type":"tool_use","id":"toolu_1","name":"dataset_profile","input":{}}""",
                    """{"type":"input_json_delta","partial_json":"{\"dataset\":"}""", """{"type":"input_json_delta","partial_json":"\"sales\"}"}""")]),
            ClaudeReply("end_turn", Block(0, """{"type":"text","text":""}""", """{"type":"text_delta","text":"12 rows."}""")));
        var chat = ClaudeStart();
        chat.Say("Look at sales");
        var call = Assert.Single((await Reply(chat)).Calls);
        Assert.Equal(("toolu_1", "dataset_profile"), (call.Id, call.Name));
        Assert.Equal("sales", JsonDocument.Parse(call.Arguments).RootElement.GetProperty("dataset").GetString());
        chat.Answer([new(call, "No such dataset", true)]);
        await Reply(chat);
        Assert.Equal("Let me look.12 rows.", _written.ToString());

        var sent = _web.Requests[1].Body;
        Assert.Equal(32_000, sent.GetProperty("max_tokens").GetInt32());
        Assert.Equal("ephemeral", sent.GetProperty("cache_control").GetProperty("type").GetString());
        Assert.False(sent.GetProperty("tools")[0].GetProperty("input_schema").GetProperty("additionalProperties").GetBoolean());
        Assert.False(sent.TryGetProperty("fallbacks", out _));
        var messages = sent.GetProperty("messages");
        Assert.Equal(["user", "assistant", "user"], messages.EnumerateArray().Select(m => m.GetProperty("role").GetString()));
        var blocks = messages[1].GetProperty("content");
        Assert.Equal(["thinking", "text", "tool_use"], blocks.EnumerateArray().Select(b => b.GetProperty("type").GetString()));
        Assert.Equal("Sig+/=", blocks[0].GetProperty("signature").GetString());
        var answer = messages[2].GetProperty("content")[0];
        Assert.Equal(("tool_result", "toolu_1", true), (answer.GetProperty("type").GetString(), answer.GetProperty("tool_use_id").GetString(), answer.GetProperty("is_error").GetBoolean()));
        Assert.Contains("No such dataset", answer.GetProperty("content").ToString());
    }

    [Theory]
    [InlineData("max_tokens", "too long")]
    [InlineData("refusal", "declined")]
    [InlineData("model_context_window_exceeded", "new chat")]
    public async Task Claude_reply_that_did_not_finish_runs_no_tools(string stop, string says)
    {
        _web.On("/v1/messages", ClaudeReply(stop, Block(0, """{"type":"tool_use","id":"toolu_1","name":"dataset_profile","input":{}}""", """{"type":"input_json_delta","partial_json":"{\"data"}""")),
            ClaudeReply("end_turn"));
        var chat = ClaudeStart();
        chat.Say("x");
        var reply = await Reply(chat);
        Assert.Empty(reply.Calls);
        Assert.Contains(says, reply.Problem);
        await Reply(chat);
        Assert.Equal(1, _web.Requests[1].Body.GetProperty("messages").GetArrayLength());
    }

    [Theory]
    [InlineData(401, "invalid x-api-key", "didn't accept the key")]
    [InlineData(400, "Your credit balance is too low", "credit balance is too low")]
    [InlineData(400, "prompt is too long: 1200000 tokens", "new chat")]
    public async Task Claude_refused_request_says_what_is_wrong(int status, string message, string says)
    {
        _web.Then("/v1/messages", (HttpStatusCode)status, JsonSerializer.Serialize(new { type = "error", error = new { type = "x", message } }));
        var chat = ClaudeStart();
        chat.Say("x");
        Assert.Contains(says, await ProblemAsync(() => Reply(chat)));
    }

    [Fact]
    public async Task Claude_error_in_the_stream_and_lost_connection_are_shown()
    {
        _web.On("/v1/messages", Sse("""{"type":"error","error":{"type":"overloaded_error","message":"Overloaded"}}"""),
            Sse("""{"type":"message_start","message":{"id":"msg_1","type":"message","role":"assistant","model":"claude-x","content":[],"stop_reason":null,"stop_sequence":null,"usage":{"input_tokens":1,"output_tokens":1}}}"""));
        var chat = ClaudeStart();
        chat.Say("x");
        Assert.Contains("Overloaded", await ProblemAsync(() => Reply(chat)));
        Assert.Contains("ended", await ProblemAsync(() => Reply(chat)));
        _web.Offline = true;
        Assert.Contains("Couldn't reach", await ProblemAsync(() => Claude.ModelsAsync("k", default)));
    }
}
