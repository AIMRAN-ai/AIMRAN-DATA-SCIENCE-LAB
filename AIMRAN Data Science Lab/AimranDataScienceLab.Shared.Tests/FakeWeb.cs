using System.Net;
using System.Text;
using System.Text.Json;

namespace AimranDataScienceLab.Shared.Tests;

/// <summary>Answers requests to any host. The last answer for an address is repeated.</summary>
internal sealed class FakeWeb : HttpMessageHandler
{
    private readonly Dictionary<string, Queue<Func<JsonElement, HttpResponseMessage>>> _answers = [];
    public sealed record Sent(string Address, Dictionary<string, string> Headers, JsonElement Body);
    public List<Sent> Requests { get; } = [];
    public bool Offline { get; set; }

    public HttpClient Client() => new(this, disposeHandler: false) { Timeout = Timeout.InfiniteTimeSpan };
    public void On(string path, params string[] bodies) { foreach (var body in bodies) Then(path, HttpStatusCode.OK, body); }
    public void On(string path, Func<JsonElement, string> answer) => Add(path, body => Make(HttpStatusCode.OK, answer(body)));
    public void Then(string path, HttpStatusCode status, string body) => Add(path, _ => Make(status, body));

    public void OnBytes(string path, byte[] bytes) => Add(path, _ => new(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) });

    private void Add(string path, Func<JsonElement, HttpResponseMessage> answer)
    {
        if (!_answers.TryGetValue(path, out var queue)) _answers[path] = queue = [];
        queue.Enqueue(answer);
    }

    private static HttpResponseMessage Make(HttpStatusCode status, string body) => new(status) { Content = new StringContent(body, Encoding.UTF8,
        body.StartsWith("event:") || body.StartsWith("data:") ? "text/event-stream" : "application/json") };

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        if (Offline) throw new HttpRequestException(HttpRequestError.ConnectionError, "Connection refused");
        var text = request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct);
        var body = text == "" ? default : JsonDocument.Parse(text).RootElement;
        lock (Requests)
        {
            Requests.Add(new(request.RequestUri!.ToString(), request.Headers.ToDictionary(h => h.Key, h => string.Join(",", h.Value), StringComparer.OrdinalIgnoreCase), body));
            var queue = _answers[request.RequestUri.AbsolutePath];
            return (queue.Count > 1 ? queue.Dequeue() : queue.Peek())(body);
        }
    }
}
