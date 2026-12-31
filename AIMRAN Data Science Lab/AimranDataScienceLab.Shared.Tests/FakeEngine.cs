using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AimranDataScienceLab.Gateway;
using AimranDataScienceLab.Gateway.Clients;
using AimranDataScienceLab.Gateway.Configuration;
using Microsoft.Extensions.Options;

namespace AimranDataScienceLab.Shared.Tests;

/// <summary>Answers the lab's real engine client over HTTP, so tests also cover the wire format.</summary>
public sealed class FakeEngine : HttpMessageHandler
{
    private static readonly JsonSerializerOptions Wire = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
    private readonly Dictionary<string, Func<JsonElement, HttpResponseMessage>> _routes = [];

    public List<(string Path, JsonElement Body)> Requests { get; } = [];
    public bool Stopped { get; set; }
    /// <summary>Like the packaged Windows edition's engines, which refuse scripts and package changes.</summary>
    public bool Managed { get; set; }
    public TimeSpan Delay { get; set; }

    public FakeEngine() => On("/health", _ => new { status = "healthy", engine = "python-ai", managed = Managed });

    public FakeEngine On(string path, Func<JsonElement, object> answer)
    {
        _routes[path] = body => new(HttpStatusCode.OK) { Content = JsonContent.Create(answer(body), options: Wire) };
        return this;
    }

    public FakeEngine Fail(string path, HttpStatusCode status, object detail)
    {
        _routes[path] = _ => new(status) { Content = JsonContent.Create(new { detail }) };
        return this;
    }

    public IPythonEngineClient Client(PythonEngineConfig? config = null)
    {
        var options = new GatewayOptions { PythonEngine = config ?? new() };
        return new PythonEngineClient(
            new HttpClient(this, disposeHandler: false)
            {
                BaseAddress = new Uri(options.PythonEngine.BaseUrl),
                Timeout = Timeout.InfiniteTimeSpan
            },
            Options.Create(options));
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        if (Stopped) throw new HttpRequestException("Connection refused (localhost:8100)", new System.Net.Sockets.SocketException(111));
        await Task.Delay(Delay, ct);
        var body = request.Content is null ? default : await request.Content.ReadFromJsonAsync<JsonElement>(ct);
        var path = request.RequestUri!.AbsolutePath;
        Requests.Add((path, body));
        return _routes.TryGetValue(path, out var answer) ? answer(body) : new(HttpStatusCode.NotFound);
    }
}
