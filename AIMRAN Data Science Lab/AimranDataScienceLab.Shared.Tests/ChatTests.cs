using System.Text.Json;
using AIMRAN_Data_Science_Lab.Models.Auth;
using AIMRAN_Data_Science_Lab.Services;
using AIMRAN_Data_Science_Lab.Services.Agent;
using AIMRAN_Data_Science_Lab.Services.Agent.Chat;
using Microsoft.Extensions.DependencyInjection;

namespace AimranDataScienceLab.Shared.Tests;

public sealed class ChatTests : IDisposable
{
    private readonly TestLab _lab;
    private readonly IServiceScope _window;
    private readonly AimranUser _ana = new() { Username = "ana", PasswordHash = "", Role = AimranRoles.DataScientist };
    private readonly ScriptedProvider _model = new();
    private readonly List<string> _ran = [];

    public ChatTests()
    {
        _lab = new TestLab(services =>
        {
            services.AddScoped<IAuthService, FakeAuth>();
            services.AddSingleton<ISecretStore, MemorySecrets>();
            services.AddSingleton<IChatProvider>(_model);
            services.AddSingleton(Tool("look", ToolRisk.Free));
            services.AddSingleton(Tool("train", ToolRisk.Ask));
            services.AddSingleton(Tool("draw", ToolRisk.Free, picture: [1, 2, 3]));
        });
        _window = _lab.OpenWindow(_ana);
    }

    private LabChat Chat => _window.ServiceProvider.GetRequiredService<LabChat>();
    private LabCalls Calls => _lab.Get<LabCalls>();
    private FakeAuth Auth => (FakeAuth)_window.ServiceProvider.GetRequiredService<IAuthService>();

    private LabTool Tool(string name, ToolRisk risk, byte[]? picture = null) => new(name, name, "For tests.", [new("n", ToolType.Integer, "How many.")],
        AimranPermission.ViewDatasets, risk, (_, _) => Task.FromResult(new LabAction(name, (_, _) =>
        {
            lock (_ran) _ran.Add(name);
            return Task.FromResult(new LabToolResult($"{name} done", Image: picture));
        })));

    private static ChatToolCall Asks(string tool, string id = "1", string arguments = "{}") => new(id, tool, arguments);

    private async Task<LabChat> ReadyAsync()
    {
        if (!await Chat.HasKeyAsync("scripted")) await Chat.SaveKeyAsync("scripted", "sk-test");
        await Chat.ChooseAsync("scripted", new ChatModel("m1", "Model 1"));
        return Chat;
    }

    private async Task<LabCall> WaitingAsync()
    {
        for (var i = 0; i < 200; i++, await Task.Delay(10))
            if (Calls.WaitingFor(_ana.UserId) is [var call, ..]) return call;
        throw new TimeoutException("Nothing asked for approval.");
    }

    [Fact]
    public async Task Reply_appears_as_it_is_written()
    {
        var chat = await ReadyAsync();
        _model.Then(text: ["Hel", "lo"]);
        var seen = new List<string>();
        chat.Changed += () => { if (chat.Items.OfType<ChatText>().LastOrDefault() is { FromPerson: false } reply) seen.Add(reply.Text); };
        await chat.SendAsync("Hi");
        Assert.Contains("Hel", seen);
        Assert.Equal([(true, "Hi"), (false, "Hello")], chat.Items.Cast<ChatText>().Select(t => (t.FromPerson, t.Text)));
        Assert.False(chat.Busy);
    }

    [Fact]
    public async Task Tool_runs_and_its_result_goes_back()
    {
        var chat = await ReadyAsync();
        _model.Then(calls: [Asks("look", arguments: "{\"n\":2}")]).Then(text: ["Looked."]);
        await chat.SendAsync("Look");
        Assert.Equal(["look"], _ran);
        Assert.Equal(["say Look", "answer 1 look done"], _model.Told);
        var action = Assert.Single(chat.Items.OfType<ChatAction>());
        Assert.Equal(("look", "look done", false), (action.Title, action.Result!.Text, action.Result.IsError));
        Assert.Contains("look", Assert.Single(_lab.Get<ActivityLog>().Recent(_ana.UserId, 5)).Tool);
    }

    [Fact]
    public async Task Picture_goes_back_with_the_result()
    {
        var chat = await ReadyAsync();
        _model.Then(calls: [Asks("draw")]).Then(text: ["Drawn."]);
        await chat.SendAsync("Draw");
        Assert.Equal(["say Draw", "answer 1 draw done, picture of 3 bytes"], _model.Told);
    }

    [Fact]
    public async Task Broken_arguments_are_reported_to_the_model()
    {
        var chat = await ReadyAsync();
        _model.Then(calls: [Asks("look", "1", "{\"n\":"), Asks("nothing", "2")]).Then();
        await chat.SendAsync("Look");
        Assert.Empty(_ran);
        Assert.StartsWith("answer 1 The arguments aren't valid JSON", _model.Told[1]);
        Assert.StartsWith("answer 2 There is no tool", _model.Told[2]);
    }

    [Fact]
    public async Task Risky_tool_waits_for_the_person()
    {
        var chat = await ReadyAsync();
        _model.Then(calls: [Asks("train")]).Then();
        var sending = chat.SendAsync("Train");
        var call = await WaitingAsync();
        Assert.Equal("AI chat (Scripted)", call.Caller.Client);
        Assert.Empty(_ran);
        Calls.Decide(_ana.UserId, call.Id, approve: true);
        await sending;
        Assert.Equal(["train"], _ran);
    }

    [Fact]
    public async Task Stop_withdraws_the_request_and_the_chat_goes_on()
    {
        var chat = await ReadyAsync();
        _model.Then(calls: [Asks("train", "1"), Asks("look", "2")]).Then(text: ["Fine."]);
        var sending = chat.SendAsync("Train");
        await WaitingAsync();
        chat.Stop();
        await sending;
        Assert.Empty(Calls.WaitingFor(_ana.UserId));
        Assert.Empty(_ran);
        Assert.Equal(3, _model.Told.Count); // Every call has an answer, or the provider refuses the next message.
        Assert.All(_model.Told.Skip(1), t => Assert.Contains("stopped", t));
        await chat.SendAsync("Never mind");
        Assert.Equal("Fine.", ((ChatText)chat.Items[^1]).Text);
    }

    [Fact]
    public async Task Reply_that_was_cut_off_runs_nothing()
    {
        var chat = await ReadyAsync();
        _model.Then(text: ["I will"], calls: [Asks("look")], problem: "The reply was cut off.");
        await chat.SendAsync("Look");
        Assert.Empty(_ran);
        Assert.Equal("The reply was cut off.", chat.Problem);
    }

    [Fact]
    public async Task Failure_is_shown_and_can_be_tried_again()
    {
        var chat = await ReadyAsync();
        _model.Fails(new ChatProblem("Scripted has no credit.")).Then(text: ["Back."]);
        await chat.SendAsync("Hi");
        Assert.Equal("Scripted has no credit.", chat.Problem);
        Assert.True(chat.CanRetry);
        await chat.RetryAsync();
        Assert.Null(chat.Problem);
        Assert.Equal("Back.", ((ChatText)chat.Items[^1]).Text);
        Assert.Equal(["say Hi"], _model.Told); // Not said twice.
    }

    [Fact]
    public async Task Endless_tool_use_stops()
    {
        var chat = await ReadyAsync();
        for (var i = 0; i < 60; i++) _model.Then(calls: [Asks("look", $"{i}")]);
        await chat.SendAsync("Look");
        Assert.Equal(LabChat.MostRounds, _ran.Count);
        Assert.Contains($"{LabChat.MostRounds}", chat.Problem);
        Assert.True(chat.CanRetry);
    }

    [Fact]
    public async Task Signing_out_stops_the_reply_and_clears_the_chat()
    {
        var chat = await ReadyAsync();
        _model.Then(calls: [Asks("train")]).Then(text: ["Secret"]);
        var sending = chat.SendAsync("Train");
        await WaitingAsync();
        await Auth.LogoutAsync();
        await sending;
        Assert.Empty(chat.Items);
        Assert.Null(chat.Model);
        Assert.False(chat.Busy);
        Assert.Empty(_ran);
    }

    [Fact]
    public async Task Changing_the_model_starts_a_new_chat_and_is_remembered()
    {
        var chat = await ReadyAsync();
        _model.Then(text: ["One"]).Then(text: ["Two"]);
        await chat.SendAsync("Hi");
        await chat.ChooseAsync("scripted", new ChatModel("m2", "Model 2"));
        Assert.Empty(chat.Items);
        await chat.SendAsync("Again");
        Assert.Equal(["m1", "m2"], _model.Started);

        using var later = _lab.OpenWindow(_ana);
        var next = later.ServiceProvider.GetRequiredService<LabChat>();
        await next.LoadAsync();
        Assert.Equal(("scripted", "m2"), (next.Provider?.Id, next.Model?.Id));
    }

    [Fact]
    public async Task Keys_belong_to_one_person()
    {
        var ben = new AimranUser { Username = "ben", PasswordHash = "", Role = AimranRoles.DataScientist };
        using var other = _lab.OpenWindow(ben);
        await Chat.SaveKeyAsync("scripted", " sk-ana ");
        var bens = other.ServiceProvider.GetRequiredService<LabChat>();
        Assert.True(await Chat.HasKeyAsync("scripted"));
        Assert.False(await bens.HasKeyAsync("scripted"));
        await ReadyAsync();
        _model.Then();
        await Chat.SendAsync("Hi");
        Assert.Equal("sk-ana", _model.Key);
        await Chat.RemoveKeyAsync("scripted");
        Assert.False(await Chat.HasKeyAsync("scripted"));
        Assert.Contains("key first", (await Assert.ThrowsAsync<ChatProblem>(() => Chat.SendAsync("Hi"))).Message);
    }

    [Theory]
    [InlineData("")]
    [InlineData("two words")]
    [InlineData("naïve")]
    public async Task Something_that_is_no_key_is_refused(string key) =>
        await Assert.ThrowsAsync<ChatProblem>(() => Chat.SaveKeyAsync("scripted", key));

    [Fact]
    public async Task Labs_that_start_together_share_the_key_to_the_saved_secrets()
    {
        using var folder = new TempFolder();
        for (var round = 0; round < 25; round++)
        {
            var place = folder[$"{round}"];
            using var start = new Barrier(8);
            var stores = await Task.WhenAll(Enumerable.Range(0, start.ParticipantCount).Select(_ => Task.Factory.StartNew(() =>
            {
                start.SignalAndWait();
                return new AIMRAN_Data_Science_Lab.Services.Auth.LocalSecretStore(place);
            }, TaskCreationOptions.LongRunning)));
            await stores[0].SetAsync("k", "sk-secret");
            foreach (var store in stores) Assert.Equal("sk-secret", await store.GetAsync("k"));
        }
    }

    [Fact]
    public async Task Stored_secrets_are_encrypted_and_for_this_account_only()
    {
        using var folder = new TempFolder();
        await new AIMRAN_Data_Science_Lab.Services.Auth.LocalSecretStore(folder["s"]).SetAsync("k", "sk-secret");
        Assert.Equal("sk-secret", await new AIMRAN_Data_Science_Lab.Services.Auth.LocalSecretStore(folder["s"]).GetAsync("k"));
        var files = Directory.GetFiles(folder["s"]);
        Assert.Equal(2, files.Length);
        foreach (var file in files)
        {
            Assert.DoesNotContain("sk-secret", File.ReadAllText(file));
            if (!OperatingSystem.IsWindows()) Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(file));
        }
    }

    [Fact]
    public async Task Change_can_be_undone_from_the_chat()
    {
        var chat = await ReadyAsync();
        _model.Then(calls: [Asks("file_write", arguments: "{\"path\":\"note.txt\",\"content\":\"hi\"}")]).Then();
        await chat.SendAsync("Write");
        var action = Assert.Single(chat.Items.OfType<ChatAction>());
        Assert.True(action.CanUndo, action.Result?.Text);
        Assert.True(File.Exists(_lab.Folder["work/note.txt"]));
        await chat.UndoAsync(action);
        Assert.False(File.Exists(_lab.Folder["work/note.txt"]));
        Assert.False(action.CanUndo);
        Assert.True(action.Undone);
    }

    public void Dispose()
    {
        _window.Dispose();
        _lab.Dispose();
    }

    private sealed class MemorySecrets : ISecretStore
    {
        private readonly Dictionary<string, string> _values = [];
        public Task SetAsync(string key, string value, CancellationToken ct = default) { _values[key] = value; return Task.CompletedTask; }
        public Task<string?> GetAsync(string key, CancellationToken ct = default) => Task.FromResult(_values.GetValueOrDefault(key));
        public Task DeleteAsync(string key, CancellationToken ct = default) { _values.Remove(key); return Task.CompletedTask; }
        public Task<IReadOnlyList<string>> ListKeysAsync(CancellationToken ct = default) => Task.FromResult<IReadOnlyList<string>>([.. _values.Keys]);
    }

    /// <summary>Plays the replies it was given and notes what it was told.</summary>
    private sealed class ScriptedProvider : IChatProvider, IChatConversation
    {
        private readonly Queue<Func<Action<string>, ChatReply>> _replies = [];
        public List<string> Told { get; } = [];
        public List<string> Started { get; } = [];
        public string? Key { get; private set; }

        public string Id => "scripted";
        public string Name => "Scripted";
        public string? KeyPage => "https://example.com/keys";
        public string SentTo => "Example";
        public Task<IReadOnlyList<ChatModel>> ModelsAsync(string? key, CancellationToken ct) => Task.FromResult<IReadOnlyList<ChatModel>>([new("m1", "Model 1")]);

        public IChatConversation Start(ChatModel model, string? key, string instructions, IReadOnlyList<LabTool> tools)
        {
            Started.Add(model.Id);
            Key = key;
            return this;
        }

        public ScriptedProvider Then(string[]? text = null, ChatToolCall[]? calls = null, string? problem = null)
        {
            _replies.Enqueue(write => { foreach (var part in text ?? []) write(part); return new ChatReply(calls ?? [], problem); });
            return this;
        }

        public ScriptedProvider Fails(Exception error) { _replies.Enqueue(_ => throw error); return this; }
        public void Say(string text) => Told.Add("say " + text);
        public void Answer(IReadOnlyList<ChatToolAnswer> answers) => Told.AddRange(answers.Select(a => $"answer {a.Call.Id} {a.Text}{(a.Image is { } image ? $", picture of {image.Length} bytes" : "")}"));
        public Task<ChatReply> ReplyAsync(Action<string> onText, CancellationToken ct) => Task.FromResult(_replies.Dequeue()(onText));
    }
}
