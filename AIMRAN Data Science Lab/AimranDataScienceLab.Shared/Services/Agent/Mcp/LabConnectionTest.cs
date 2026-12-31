using ModelContextProtocol.Client;

namespace AIMRAN_Data_Science_Lab.Services.Agent.Mcp;

public sealed record ConnectionTestResult(bool Works, string Text);

/// <summary>Connects to the lab the way a tool does. It uses a secret of its own, because the tools' secrets can't be read back.</summary>
public sealed class LabConnectionTest(LabMcpServer server, LabConnections connections)
{
    public async Task<ConnectionTestResult> RunAsync(Guid user)
    {
        if (server.Url is not { } url) return new(false, "The lab isn't running for tools yet. Connect a tool first.");
        var (connection, token) = connections.Create(user, "Connection test");
        try
        {
            using var patience = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            // Straight to this computer, even where a proxy is set.
            using var http = new HttpClient(new SocketsHttpHandler { UseProxy = false });
            await using var transport = new HttpClientTransport(new HttpClientTransportOptions
            {
                Endpoint = new Uri(url), TransportMode = HttpTransportMode.StreamableHttp,
                AdditionalHeaders = new Dictionary<string, string> { ["Authorization"] = "Bearer " + token }
            }, http);
            await using var client = await McpClient.CreateAsync(transport, cancellationToken: patience.Token);
            var tools = await client.ListToolsAsync(cancellationToken: patience.Token);
            return new(true, $"The lab answers on {url} and offers {tools.Count} tools.");
        }
        catch (OperationCanceledException) { return new(false, $"The lab didn't answer on {url} within 10 seconds. A firewall or security program may be blocking it."); }
        catch (Exception error) when (error is HttpRequestException or IOException or ModelContextProtocol.McpException)
        {
            return new(false, $"The lab couldn't be reached on {url}. ({error.Message})");
        }
        finally { connections.Revoke(user, connection.Id); }
    }
}
