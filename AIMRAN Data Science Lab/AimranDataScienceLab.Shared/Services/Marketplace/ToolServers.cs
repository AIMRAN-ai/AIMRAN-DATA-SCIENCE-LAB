using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using AIMRAN_Data_Science_Lab.Models.Auth;
using AIMRAN_Data_Science_Lab.Services.Agent;
using AIMRAN_Data_Science_Lab.Services.Agent.Chat;
using AimranDataScienceLab.Engine.Data;
using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace AIMRAN_Data_Science_Lab.Services.Marketplace;

/// <summary>A tool server a person added.</summary>
/// <param name="Key">Starts the names of its tools.</param>
/// <param name="Tools">The tools it offers. Null while it isn't running.</param>
public sealed record ToolServer(string Id, Guid UserId, string Key, ToolServerListing Listing, ToolServerSetup Setup, bool On, DateTime AddedAt)
{
    public IReadOnlyList<LabTool>? Tools { get; init; }
}

/// <summary>
/// The tool servers people added. Each starts when it is first needed, and its tools join the lab's in the chat.
/// Every call waits for approval, because the lab can't know what a tool really does.
/// </summary>
public sealed partial class ToolServers(SqliteConnectionFactory db, ISecretStore secrets, LabToolCatalog catalog, TimeProvider clock) : IAsyncDisposable, IDisposable
{
    private sealed record Running(McpClient Client, IReadOnlyList<LabTool> Tools);

    // What a program needs to find its files and reach the internet. Nothing else of the lab's is passed on.
    private static readonly string[] PassedOn =
        ["HTTP_PROXY", "HTTPS_PROXY", "NO_PROXY", "http_proxy", "https_proxy", "no_proxy", "NODE_EXTRA_CA_CERTS", "SSL_CERT_FILE", "REQUESTS_CA_BUNDLE",
         // Where Windows and its parts are. Programs there count on these, and the MCP library's own list leaves them out.
         "WINDIR", "COMSPEC", "PROGRAMDATA"];

    private static readonly TimeSpan LongestWait = TimeSpan.FromSeconds(20);
    internal TimeSpan LongestCall { get; set; } = TimeSpan.FromMinutes(10);
    private readonly Dictionary<string, Task<Running>> _running = [];
    private readonly HttpClient _http = ChatHttp.Client();

    public IReadOnlyList<ToolServer> List(Guid user) =>
        [.. db.Query("SELECT id, user_id, key, listing, setup, enabled, added_at FROM agent_tool_servers WHERE user_id = $0 ORDER BY added_at", row => new ToolServer(
            row.GetString(0), Guid.Parse(row.GetString(1)), row.GetString(2), JsonSerializer.Deserialize<ToolServerListing>(row.GetString(3))!,
            JsonSerializer.Deserialize<ToolServerSetup>(row.GetString(4))!, row.GetInt64(5) != 0,
            DateTime.Parse(row.GetString(6), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind)), user.ToString()).Select(s => s with { Tools = ToolsOf(s.Id) })];

    /// <summary>Starts the server, and keeps it only if that works.</summary>
    public async Task<ToolServer> AddAsync(Guid user, ToolServerListing listing, ToolServerSetup setup, IReadOnlyDictionary<string, string> values, CancellationToken ct)
    {
        setup.Fill(values);
        var key = Tidy().Replace(listing.Name.Split('/')[^1].ToLowerInvariant(), "-").Replace('_', '-').Trim('-');
        key = key.Length switch { 0 => "tools", > 24 => key[..24], _ => key };
        var taken = List(user).Select(s => s.Key).ToHashSet();
        // No tool may share its name with another server's or one of the lab's.
        for (var (n, plain) = (2, key); taken.Contains(key) || catalog.Offered.Any(t => t.Name.StartsWith(key + "_")); n++) key = $"{plain}-{n}";

        var server = new ToolServer(Guid.NewGuid().ToString("N"), user, key, listing with { Setups = [] }, setup, true, clock.GetUtcNow().UtcDateTime);
        await secrets.SetAsync(Secret(server.Id), JsonSerializer.Serialize(values), ct);
        try
        {
            var running = await StartedAsync(server, ct);
            db.Execute("INSERT INTO agent_tool_servers (id, user_id, key, listing, setup, enabled, added_at) VALUES ($0, $1, $2, $3, $4, 1, $5)", server.Id, user.ToString(), key,
                JsonSerializer.Serialize(server.Listing), JsonSerializer.Serialize(setup), server.AddedAt.ToString("O", CultureInfo.InvariantCulture));
            return server with { Tools = running.Tools };
        }
        catch
        {
            await ForgetAsync(server.Id);
            throw;
        }
    }

    public async Task TurnAsync(Guid user, string id, bool on)
    {
        if (List(user).FirstOrDefault(s => s.Id == id) is not { } server) return;
        db.Execute("UPDATE agent_tool_servers SET enabled = $0 WHERE id = $1", on ? 1 : 0, id);
        if (on) await StartedAsync(server, CancellationToken.None);
        else await StopAsync(id);
    }

    public async Task RemoveAsync(Guid user, string id)
    {
        if (db.Execute("DELETE FROM agent_tool_servers WHERE id = $0 AND user_id = $1", id, user.ToString()) > 0) await ForgetAsync(id);
    }

    /// <summary>The tools of this person's servers. Starts those that aren't running, and says which couldn't.</summary>
    public async Task<(IReadOnlyList<LabTool> Tools, IReadOnlyList<string> Problems)> ToolsAsync(Guid user, CancellationToken ct)
    {
        var started = await Task.WhenAll(List(user).Where(s => s.On).Select(async server =>
        {
            try { return ((await StartedAsync(server, ct).WaitAsync(LongestWait, ct)).Tools, Problem: (string?)null); }
            catch (ChatProblem problem) { return ([], problem.Message); }
            catch (TimeoutException) { return ([], $"{server.Listing.Title} is still starting. Its tools will be in your next chat."); }
        }));
        return ([.. started.SelectMany(s => s.Tools)], [.. started.Select(s => s.Problem).OfType<string>()]);
    }

    /// <summary>A tool of a server that runs for this person.</summary>
    public LabTool? Find(Guid user, string name) => List(user).Where(s => s.On).SelectMany(s => s.Tools ?? []).FirstOrDefault(t => t.Name == name);

    private IReadOnlyList<LabTool>? ToolsOf(string id)
    {
        lock (_running) return _running.GetValueOrDefault(id) is { IsCompletedSuccessfully: true } running ? running.Result.Tools : null;
    }

    private async Task<Running> StartedAsync(ToolServer server, CancellationToken ct)
    {
        Task<Running> start;
        lock (_running)
        {
            if (!_running.TryGetValue(server.Id, out start!) || start.IsFaulted || start.IsCanceled) _running[server.Id] = start = StartAsync(server);
        }
        return await start.WaitAsync(ct);
    }

    private async Task<Running> StartAsync(ToolServer server)
    {
        var name = server.Listing.Title;
        var values = JsonSerializer.Deserialize<Dictionary<string, string>>(await secrets.GetAsync(Secret(server.Id)) ?? "{}")!;
        var start = server.Setup.Fill(values);
        var said = new Queue<string>();
        using var patience = new CancellationTokenSource(TimeSpan.FromMinutes(3)); // The first start downloads the program.
        McpClient? client = null;
        try
        {
            client = await McpClient.CreateAsync(start.Url is not null
                ? new HttpClientTransport(new HttpClientTransportOptions
                {
                    Endpoint = new Uri(start.Url), TransportMode = server.Setup.Sse ? HttpTransportMode.Sse : HttpTransportMode.StreamableHttp,
                    AdditionalHeaders = start.Environment.ToDictionary()
                }, _http)
                : new StdioClientTransport(Program(server, start, line =>
                {
                    lock (said)
                    {
                        said.Enqueue(line);
                        if (said.Count > 8) said.Dequeue();
                    }
                })), new McpClientOptions { ClientInfo = new Implementation { Name = "aimran-lab", Version = "1.0.0" } }, cancellationToken: patience.Token);
            var tools = await client.ListToolsAsync(cancellationToken: patience.Token);
            return new(client, Tools(server, start, client, tools));
        }
        catch (Exception error)
        {
            if (client is not null) await client.DisposeAsync();
            if (error is ChatProblem) throw;
            string heard;
            lock (said) heard = string.Join('\n', said);
            foreach (var secret in server.Setup.Fields.Where(f => f.Secret).Select(f => values.GetValueOrDefault(f.Id)).Where(v => v is { Length: > 3 })) heard = heard.Replace(secret!, "‹hidden›");
            throw new ChatProblem(error switch
            {
                OperationCanceledException => $"{name} didn't start within 3 minutes.",
                HttpRequestException { StatusCode: System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden } =>
                    $"{name} didn't accept the sign-in. Check the key. Servers that need a sign-in on a web page don't work here yet.",
                _ => $"{name} didn't start. {(heard.Length > 0 ? "It said: " + heard : error.Message)}"
            }, error);
        }
    }

    /// <summary>What any program needs to start and reach the internet. The lab's own keys and settings are not in it.</summary>
    internal static Dictionary<string, string?> PlainEnvironment()
    {
        var environment = StdioClientTransportOptions.GetDefaultEnvironmentVariables();
        foreach (var name in PassedOn)
            if (Environment.GetEnvironmentVariable(name) is { } value) environment[name] = value;
        return environment;
    }

    private static StdioClientTransportOptions Program(ToolServer server, ToolServerStart start, Action<string> heard)
    {
        if (!OnPath(start.Program!))
            throw new ChatProblem($"{server.Listing.Title} needs {(start.Program == "npx" ? "Node.js. Install it from nodejs.org" : "uv. Install it from docs.astral.sh/uv")}, then restart the lab.");
        var environment = PlainEnvironment();
        foreach (var (name, value) in start.Environment) environment[name] = value;
        return new()
        {
            Name = server.Key, Command = start.Program!, Arguments = [.. start.Arguments], EnvironmentVariables = environment, InheritEnvironmentVariables = false,
            // An empty folder: npx prefers a program it finds where it starts, and the lab's folder is open to AI.
            WorkingDirectory = Directory.CreateDirectory(Folder(server.Id)).FullName, StandardErrorLines = heard
        };
    }

    private static bool OnPath(string program) => (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator).Where(p => p.Length > 0)
        .Any(folder => (OperatingSystem.IsWindows() ? (string[])[".exe", ".cmd", ".bat"] : [""]).Any(end => File.Exists(Path.Combine(folder, program + end))));

    private List<LabTool> Tools(ToolServer server, ToolServerStart start, McpClient client, IEnumerable<McpClientTool> offered)
    {
        var tools = new List<LabTool>();
        foreach (var tool in offered)
        {
            var name = $"{server.Key}_{Tidy().Replace(tool.Name, "-")}";
            if (name.Length > 60) name = name[..60];
            for (var (n, plain) = (2, name); tools.Any(t => t.Name == name); n++) name = $"{plain}-{n}";
            var title = $"{server.Listing.Title}: {ApprovalText.Line(tool.Name)}";
            var about = tool.Description is { Length: > 1000 } long_ ? long_[..1000] + "…" : tool.Description;
            tools.Add(new(name, title, $"From the added tool server {server.Listing.Title}. {about}", [], AimranPermission.InstallExtension, ToolRisk.Ask,
                (_, _) => Task.FromResult(new LabAction($"Use {tool.Name}, a tool of {server.Listing.Title} ({(start.Url is null ? "runs on this computer" : "sent to " + new Uri(start.Url).Host)})",
                    (context, ct) => CallAsync(server, client, tool.Name, context.Arguments, ct))))
            {
                OwnSchema = JsonNode.Parse(tool.JsonSchema.GetRawText())!.AsObject()
            });
        }
        return tools;
    }

    private async Task<LabToolResult> CallAsync(ToolServer server, McpClient client, string tool, LabArguments arguments, CancellationToken ct)
    {
        CallToolResult result;
        using var patience = CancellationTokenSource.CreateLinkedTokenSource(ct);
        patience.CancelAfter(LongestCall);
        try { result = await client.CallToolAsync(tool, JsonSerializer.Deserialize<Dictionary<string, object?>>(arguments.Json), cancellationToken: patience.Token); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return LabToolResult.Error($"{server.Listing.Title} didn't answer within {LongestCall.TotalMinutes:0} minutes. It may still be working on this.");
        }
        catch (McpException error) { return LabToolResult.Error(error.Message); }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            await StopAsync(server.Id); // It is gone. The next use starts it again.
            return LabToolResult.Error($"{server.Listing.Title} stopped working. It may or may not have done this. ({error.Message})");
        }
        var text = string.Join('\n', result.Content.OfType<TextContentBlock>().Select(t => t.Text));
        var picture = result.Content.OfType<ImageContentBlock>().FirstOrDefault(i => i.MimeType == "image/png");
        return new(text.Length > 0 ? text : picture is not null ? "It returned a picture." : "It returned nothing.", result.IsError == true, picture?.DecodedData.ToArray());
    }

    private async Task StopAsync(string id)
    {
        Task<Running>? running;
        lock (_running) _running.Remove(id, out running);
        if (running is null) return;
        try { await (await running).Client.DisposeAsync(); }
        catch (Exception) { /* It never started, or has already gone. */ }
    }

    private async Task ForgetAsync(string id)
    {
        await StopAsync(id);
        await secrets.DeleteAsync(Secret(id));
        try { Directory.Delete(Folder(id), recursive: true); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { /* Never made, or still in use. */ }
    }

    public async ValueTask DisposeAsync()
    {
        List<string> ids;
        lock (_running) ids = [.. _running.Keys];
        await Task.WhenAll(ids.Select(StopAsync));
    }

    public void Dispose() => Task.Run(async () => await DisposeAsync()).Wait(TimeSpan.FromSeconds(10));

    private static string Secret(string id) => $"tool-server/{id}";
    private static string Folder(string id) => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AIMRAN-DataScience", "tool-servers", id);

    [GeneratedRegex("[^A-Za-z0-9_-]+")]
    private static partial Regex Tidy();
}
