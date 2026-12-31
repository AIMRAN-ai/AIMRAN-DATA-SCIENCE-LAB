using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using AIMRAN_Data_Science_Lab.Models.Auth;
using AIMRAN_Data_Science_Lab.Services;
using AIMRAN_Data_Science_Lab.Services.Agent;
using AIMRAN_Data_Science_Lab.Services.Agent.Mcp;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace AimranDataScienceLab.Shared.Tests;

public sealed class McpServerTests : IAsyncLifetime
{
    private const string Hello = """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18","capabilities":{},"clientInfo":{"name":"t","version":"1"}}}""";
    private readonly TestLab _lab = new(services => services.AddScoped<IAuthService, FakeAuth>());
    private readonly AimranUser _ana = new() { Username = "ana", PasswordHash = "", Role = AimranRoles.Admin };
    private readonly int _port = FreePort();
    private IServiceScope _window = null!;
    private LabConnection _connection = null!;
    private string _token = null!;

    private LabMcpServer Server => _lab.Get<LabMcpServer>();
    private LabConnections Connections => _lab.Get<LabConnections>();

    public async Task InitializeAsync()
    {
        _window = _lab.OpenWindow(_ana);
        (_connection, _token) = Connections.Create(_ana.UserId, "Codex");
        await Server.StartAsync(_port);
    }

    public async Task DisposeAsync()
    {
        await Server.StopAsync();
        _window.Dispose();
        _lab.Dispose();
    }

    private static int FreePort()
    {
        using var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        return ((IPEndPoint)probe.LocalEndpoint).Port;
    }

    private Task<McpClient> ClientAsync(string token) => McpClient.CreateAsync(new HttpClientTransport(new HttpClientTransportOptions
    {
        Endpoint = new Uri(Server.Url!), TransportMode = HttpTransportMode.StreamableHttp,
        AdditionalHeaders = new Dictionary<string, string> { ["Authorization"] = "Bearer " + token }
    }));

    private async Task<HttpStatusCode> Post(Action<HttpRequestMessage> change, string? token = null, string body = Hello)
    {
        using var http = new HttpClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, Server.Url) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        request.Headers.Accept.ParseAdd("application/json, text/event-stream");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token ?? _token);
        change(request);
        using var response = await http.SendAsync(request);
        return response.StatusCode;
    }

    private static string Text(CallToolResult result) => string.Join("\n", result.Content.OfType<TextContentBlock>().Select(t => t.Text));

    [Fact]
    public async Task Lists_and_calls_tools()
    {
        await using var client = await ClientAsync(_token);
        Assert.Contains("approve", client.ServerInstructions);
        var tools = await client.ListToolsAsync();
        Assert.Contains(tools, t => t.Name == "dataset_list");
        Assert.DoesNotContain(tools, t => t.Name == "model_delete");
        Assert.True(tools.Single(t => t.Name == "dataset_list").ProtocolTool.Annotations!.ReadOnlyHint);
        Assert.False(tools.Single(t => t.Name == "model_train").ProtocolTool.Annotations!.ReadOnlyHint);

        var made = await client.CallToolAsync("project_create", new Dictionary<string, object?> { ["name"] = "Shop" });
        Assert.NotEqual(true, made.IsError);
        Assert.Single(await _lab.Get<IProjectService>().GetAllAsync());
        Assert.Equal("Codex", _lab.Get<ActivityLog>().Recent(_ana.UserId, 1)[0].Client);
        Assert.True((await client.CallToolAsync("dataset_preview", new Dictionary<string, object?> { ["dataset"] = "nothing" })).IsError);
    }

    [Fact]
    public async Task Pictures_arrive_as_pictures()
    {
        _lab.Engine.On("/api/visualization/generate", _ => new { chart_type = "bar", figure_base64 = "iVBORw0KGgo=", python_code = "plt" });
        await _lab.ImportAsync("visits", "a,b\n1,2\n");
        await using var client = await ClientAsync(_token);
        var result = await client.CallToolAsync("chart_create", new Dictionary<string, object?> { ["dataset"] = "visits", ["type"] = "histogram", ["x"] = "a" });
        Assert.Equal("image/png", Assert.Single(result.Content.OfType<ImageContentBlock>()).MimeType);
    }

    [Fact]
    public async Task Wrong_or_missing_token_is_refused()
    {
        Assert.Equal(HttpStatusCode.OK, await Post(_ => { }));
        Assert.Equal(HttpStatusCode.Unauthorized, await Post(_ => { }, new string('0', 64)));
        Assert.Equal(HttpStatusCode.Unauthorized, await Post(r => r.Headers.Authorization = null));
    }

    [Fact]
    public async Task Revoked_token_is_refused()
    {
        Connections.Revoke(_ana.UserId, _connection.Id);
        Assert.Equal(HttpStatusCode.Unauthorized, await Post(_ => { }));
        Assert.Empty(Connections.List(_ana.UserId));
    }

    [Fact]
    public void Someone_else_cannot_revoke_a_connection()
    {
        Connections.Revoke(Guid.NewGuid(), _connection.Id);
        Assert.Single(Connections.List(_ana.UserId));
    }

    [Fact]
    public async Task The_token_is_never_stored()
    {
        Assert.Matches("^[0-9a-f]{64}$", _token);
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        foreach (var file in Directory.GetFiles(_lab.Folder.Path, "*.db*", SearchOption.AllDirectories))
        {
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var reader = new StreamReader(stream, Encoding.Latin1);
            Assert.DoesNotContain(_token, await reader.ReadToEndAsync());
        }
    }

    [Theory]
    [InlineData("http://evil.example")]
    [InlineData("null")]
    [InlineData("http://127.0.0.1.evil.example")]
    public async Task Foreign_origin_is_refused(string origin) =>
        Assert.Equal(HttpStatusCode.Forbidden, await Post(r => r.Headers.TryAddWithoutValidation("Origin", origin)));

    [Fact]
    public async Task Foreign_host_is_refused() =>
        Assert.Equal(HttpStatusCode.Forbidden, await Post(r => r.Headers.Host = $"evil.example:{_port}"));

    [Fact]
    public async Task Other_computers_cannot_reach_it()
    {
        foreach (var address in (await Dns.GetHostAddressesAsync(Dns.GetHostName(), AddressFamily.InterNetwork)).Where(a => !IPAddress.IsLoopback(a)))
        {
            using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            await Assert.ThrowsAsync<SocketException>(() => socket.ConnectAsync(address, _port));
        }
    }

    [Fact]
    public async Task Bad_requests_do_not_stop_the_server()
    {
        Assert.Equal(HttpStatusCode.BadRequest, await Post(_ => { }, body: "not json"));
        Assert.Equal(HttpStatusCode.MethodNotAllowed, await Post(r => { r.Method = HttpMethod.Get; r.Content = null; }));
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, await Post(_ => { }, body: new string(' ', LabMcpServer.LargestRequest + 1)));
        Assert.Equal(HttpStatusCode.OK, await Post(_ => { }));
    }

    [Fact]
    public async Task Busy_port_gives_a_clear_error()
    {
        await Server.StopAsync();
        using var other = new TcpListener(IPAddress.Loopback, _port);
        other.Start();
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => Server.StartAsync(_port));
        Assert.Contains(_port.ToString(), error.Message);
        Assert.Null(Server.Url);
    }

    [Fact]
    public async Task Waiting_call_returns_before_the_client_gives_up()
    {
        Server.Patience = TimeSpan.FromMilliseconds(200);
        await _lab.ImportAsync("visits", "a,b\n1,2\n");
        await using var client = await ClientAsync(_token);
        var waiting = Text(await client.CallToolAsync("dataset_delete", new Dictionary<string, object?> { ["dataset"] = "visits" }));
        Assert.Contains("call_status", waiting);
        var call = Assert.Single(_lab.Get<LabCalls>().WaitingFor(_ana.UserId));
        _lab.Get<LabCalls>().Decide(_ana.UserId, call.Id, approve: true);
        Server.Patience = TimeSpan.FromSeconds(10);
        Assert.Contains("Deleted visits", Text(await client.CallToolAsync("call_status", new Dictionary<string, object?> { ["call_id"] = call.Id })));
    }

    [Fact]
    public async Task Runs_only_while_something_is_connected()
    {
        await Server.StopAsync();
        Server.Port = FreePort();
        await Server.MatchConnectionsAsync();
        Assert.NotNull(Server.Url);
        Connections.Revoke(_ana.UserId, _connection.Id);
        await Server.MatchConnectionsAsync();
        Assert.Null(Server.Url);
    }
}
