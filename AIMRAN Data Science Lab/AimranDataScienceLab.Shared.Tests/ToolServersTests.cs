using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using AIMRAN_Data_Science_Lab.Models.Auth;
using AIMRAN_Data_Science_Lab.Services;
using AIMRAN_Data_Science_Lab.Services.Agent;
using AIMRAN_Data_Science_Lab.Services.Agent.Chat;
using AIMRAN_Data_Science_Lab.Services.Agent.Mcp;
using AIMRAN_Data_Science_Lab.Services.Marketplace;
using Microsoft.Extensions.DependencyInjection;

namespace AimranDataScienceLab.Shared.Tests;

/// <summary>An added tool server, played by a second lab's own endpoint.</summary>
public sealed class ToolServersTests : IAsyncLifetime
{
    private readonly TestLab _other = new(services => services.AddScoped<IAuthService, FakeAuth>());
    private readonly TestLab _lab = new(services => services.AddScoped<IAuthService, FakeAuth>());
    private readonly AimranUser _ana = new() { Username = "ana", PasswordHash = "", Role = AimranRoles.Admin };
    private IServiceScope _window = null!, _otherWindow = null!;
    private string _token = null!;
    private ToolServerListing _listing = null!;
    private ToolServers Servers => _lab.Get<ToolServers>();
    private Dictionary<string, string> Values => new() { ["env:Authorization"] = "Bearer " + _token };

    public async Task InitializeAsync()
    {
        (_window, _otherWindow) = (_lab.OpenWindow(_ana), _other.OpenWindow(_ana));
        using var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        _token = _other.Get<LabConnections>().Create(_ana.UserId, "x").Token;
        await _other.Get<LabMcpServer>().StartAsync(port);
        var setup = new ToolServerSetup("127.0.0.1", null, [], [new("Authorization", ToolServerSetup.Mark("env:Authorization"))], $"http://127.0.0.1:{port}/mcp", false,
            [new("env:Authorization", "Authorization", "", true, true, null, [])]);
        _listing = new("io.example/other-lab", "Other lab", "1.0.0", "A lab", null, [setup], null);
    }

    public async Task DisposeAsync()
    {
        await Servers.DisposeAsync();
        _window.Dispose();
        _otherWindow.Dispose();
        _lab.Dispose();
        _other.Dispose();
    }

    private Task<ToolServer> AddAsync() => Servers.AddAsync(_ana.UserId, _listing, _listing.Setups[0], Values, default);

    [Fact]
    public async Task Added_tools_always_ask_and_then_run()
    {
        var server = await AddAsync();
        Assert.True(server.Tools!.Count > 30);
        var (tools, problems) = await Servers.ToolsAsync(_ana.UserId, default);
        Assert.Empty(problems);
        Assert.All(tools, t => Assert.Equal(ToolRisk.Ask, t.Risk));
        Assert.All(tools, t => Assert.Matches("^[a-zA-Z0-9_-]{1,64}$", t.Name));
        var write = tools.Single(t => t.Name == "other-lab_file_write");
        Assert.Contains("Other lab", write.Description);
        Assert.Contains("content", write.Schema()["properties"]!.ToJsonString());

        var call = _lab.Get<LabToolRunner>().CallAsync(new(_ana.UserId, "AI chat", "c"), write.Name,
            JsonDocument.Parse("""{"path":"a.txt","content":"hi"}""").RootElement, TimeSpan.FromSeconds(20), default);
        LabCall waiting;
        while ((waiting = _lab.Get<LabCalls>().WaitingFor(_ana.UserId).FirstOrDefault()!) is null) await Task.Delay(20);
        Assert.Contains("Other lab", waiting.Summary);
        Assert.False(File.Exists(_other.Workspace.Resolve("a.txt")));
        _lab.Get<LabCalls>().Decide(_ana.UserId, waiting.Id, true);
        var result = await call;
        Assert.False(result.IsError, result.Text);
        Assert.Equal("hi", File.ReadAllText(_other.Workspace.Resolve("a.txt")));
    }

    [Fact]
    public async Task Tools_belong_to_the_person_who_added_them()
    {
        await AddAsync();
        Assert.Empty((await Servers.ToolsAsync(Guid.NewGuid(), default)).Tools);
        Assert.Null(Servers.Find(Guid.NewGuid(), "other-lab_file_write"));
    }

    [Fact]
    public async Task Turned_off_or_removed_server_offers_nothing()
    {
        var server = await AddAsync();
        await Servers.TurnAsync(_ana.UserId, server.Id, on: false);
        Assert.Empty((await Servers.ToolsAsync(_ana.UserId, default)).Tools);
        Assert.Null(Servers.Find(_ana.UserId, "other-lab_file_write"));
        await Servers.TurnAsync(_ana.UserId, server.Id, on: true);
        Assert.NotEmpty((await Servers.ToolsAsync(_ana.UserId, default)).Tools);
        await Servers.RemoveAsync(_ana.UserId, server.Id);
        Assert.Empty(Servers.List(_ana.UserId));
        Assert.Null(await _lab.Get<ISecretStore>().GetAsync($"tool-server/{server.Id}"));
    }

    [Fact]
    public async Task Server_that_does_not_start_is_not_kept()
    {
        _token = "wrong";
        await Assert.ThrowsAsync<ChatProblem>(AddAsync);
        Assert.Empty(Servers.List(_ana.UserId));
    }

    [Fact]
    public async Task Server_that_stopped_is_reported_and_others_stay()
    {
        await AddAsync();
        await Servers.DisposeAsync();
        await _other.Get<LabMcpServer>().StopAsync();
        var (tools, problems) = await Servers.ToolsAsync(_ana.UserId, default);
        Assert.Empty(tools);
        Assert.Contains("Other lab", Assert.Single(problems));
    }

    [Fact]
    public async Task Same_server_twice_gets_its_own_tool_names()
    {
        await AddAsync();
        await AddAsync();
        var (tools, _) = await Servers.ToolsAsync(_ana.UserId, default);
        Assert.Equal(tools.Count, tools.Select(t => t.Name).Distinct().Count());
    }

    [Fact]
    public async Task Chat_offers_added_tools_and_says_what_is_missing()
    {
        await AddAsync();
        var web = new FakeWeb();
        web.On("/api/chat", """{"message":{"role":"assistant","content":"Hi"},"done":true,"done_reason":"stop"}""");
        using var lab = _window.ServiceProvider.CreateScope();
        var services = _window.ServiceProvider;
        using var chat = new LabChat(services.GetRequiredService<IAuthService>(), _lab.Get<LabToolRunner>(), _lab.Get<LabToolCatalog>(), Servers, _lab.Get<LabCalls>(),
            _lab.Get<UndoStore>(), _lab.Get<ChatKeys>(), [new OllamaChat(web.Client(), null)]);
        await chat.ChooseAsync("ollama", new("m", "m", null, 8000));
        await chat.SendAsync("Hello");
        Assert.Contains("other-lab_file_write", web.Requests[0].Body.GetProperty("tools").EnumerateArray().Select(t => t.GetProperty("function").GetProperty("name").GetString()));
        Assert.DoesNotContain(chat.Items, i => i is ChatNotice);

        await Servers.DisposeAsync();
        await _other.Get<LabMcpServer>().StopAsync();
        chat.NewChat();
        await chat.SendAsync("Hello again");
        Assert.Contains("Other lab", Assert.IsType<ChatNotice>(chat.Items[1]).Text);
        Assert.Equal("Hi", Assert.IsType<ChatText>(chat.Items[2]).Text);
        Assert.Equal("Hello again", web.Requests[^1].Body.GetProperty("messages")[1].GetProperty("content").GetString());
    }

    [Fact]
    public async Task Tool_names_never_match_the_labs_own()
    {
        _listing = _listing with { Name = "io.example/file" };
        Assert.Equal("file-2", (await AddAsync()).Key);
    }

    [Fact]
    public async Task Tool_that_never_answers_is_given_up()
    {
        await AddAsync();
        Servers.LongestCall = TimeSpan.Zero;
        var call = _lab.Get<LabToolRunner>().CallAsync(new(_ana.UserId, "AI chat", "c"), "other-lab_lab_status", default, TimeSpan.FromSeconds(20), default);
        LabCall? waiting;
        while ((waiting = _lab.Get<LabCalls>().WaitingFor(_ana.UserId).FirstOrDefault()) is null) await Task.Delay(20);
        _lab.Get<LabCalls>().Decide(_ana.UserId, waiting.Id, true);
        var result = await call;
        Assert.True(result.IsError);
        Assert.Contains("didn't answer", result.Text);
    }
}
