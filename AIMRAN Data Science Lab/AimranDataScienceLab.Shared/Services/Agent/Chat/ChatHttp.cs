using System.Net;
using System.Net.Http.Json;
using System.Net.ServerSentEvents;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace AIMRAN_Data_Science_Lab.Services.Agent.Chat;

/// <summary>What talking to every provider has in common. Everything that goes wrong becomes a sentence for the person.</summary>
internal static partial class ChatHttp
{
    public const string CutOff = "The reply got too long and was cut off. Ask for less at once.";
    public const string Declined = "The model declined to answer this.";
    public const string TooMuch = "This chat is too long for the model. Start a new chat.";
    public const string Unseen = "\n[You can't see the picture. The person can.]";

    public static string Lost(string provider) => $"The connection to {provider} ended before the reply was complete.";

    // A redirect is an error: the key must not travel to an address nobody chose.
    public static HttpClient Client(bool redirects = false) => new(new SocketsHttpHandler
    {
        AllowAutoRedirect = redirects,
        ConnectTimeout = TimeSpan.FromSeconds(15),
        PooledConnectionLifetime = TimeSpan.FromMinutes(5)
    }) { Timeout = Timeout.InfiniteTimeSpan }; // A reply can take minutes. The person can stop it.

    public static HttpRequestMessage Post(string address, JsonNode body) => new(HttpMethod.Post, address) { Content = JsonContent.Create(body) };

    /// <summary>Sends the request and returns the answer once its headers are here. Throws a ChatProblem for anything but success.</summary>
    public static async Task<HttpResponseMessage> SendAsync(this HttpClient http, string provider, HttpRequestMessage request, CancellationToken ct, string? offline = null)
    {
        HttpResponseMessage answer;
        try { answer = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct); }
        catch (Exception error) when (error is HttpRequestException or IOException || error is OperationCanceledException && !ct.IsCancellationRequested)
        {
            throw new ChatProblem(offline ?? $"Couldn't reach {provider}. Check the internet connection. ({error.Message})", error);
        }
        if (answer.IsSuccessStatusCode) return answer;
        using (answer)
        {
            string body;
            try { body = await answer.Content.ReadAsStringAsync(ct); }
            catch (Exception error) when (error is HttpRequestException or IOException) { body = ""; }
            var problem = Refused(provider, (int)answer.StatusCode, Detail(body));
            problem.Status = (int)answer.StatusCode;
            throw problem;
        }
    }

    public static async Task<JsonElement> JsonAsync(this HttpClient http, string provider, HttpRequestMessage request, CancellationToken ct, string? offline = null)
    {
        using var patience = CancellationTokenSource.CreateLinkedTokenSource(ct);
        patience.CancelAfter(TimeSpan.FromSeconds(30));
        try
        {
            using var answer = await http.SendAsync(provider, request, patience.Token, offline);
            return await answer.Content.ReadFromJsonAsync<JsonElement>(patience.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new ChatProblem($"{provider} didn't answer within 30 seconds."); }
        catch (Exception error) when (error is JsonException or HttpRequestException or IOException) { throw new ChatProblem($"{provider} sent an answer the lab can't read.", error); }
    }

    public static ChatProblem Refused(string provider, int status, string detail)
    {
        if (status == 401 || detail.Contains("API key not valid", StringComparison.OrdinalIgnoreCase))
            return new($"{provider} didn't accept the key. Check it, or make a new one."); // The provider's own text can repeat part of the key.
        if (detail.Contains("context", StringComparison.OrdinalIgnoreCase) && detail.Contains("length", StringComparison.OrdinalIgnoreCase)
            || detail.Contains("prompt is too long", StringComparison.OrdinalIgnoreCase)) return new(TooMuch);
        return new(status switch
        {
            403 => $"{provider} doesn't allow this for your key.",
            429 => $"{provider} is limiting this key: too many requests, or no credit left.",
            >= 500 => $"{provider} has a problem right now (error {status}). Try again in a moment.",
            _ => $"{provider} refused the request (error {status})."
        } + (detail == "" ? "" : $" It says: {detail}"));
    }

    public static ChatProblem Failed(string provider, string detail) =>
        Refused(provider, 0, detail) is { Message: TooMuch } tooMuch ? tooMuch : new($"{provider} stopped with an error: {(detail == "" ? "no reason given" : detail)}");

    /// <summary>The provider's own words from an error body, short enough to show.</summary>
    private static string Detail(string body)
    {
        try
        {
            using var json = JsonDocument.Parse(body);
            var error = json.RootElement.ValueKind == JsonValueKind.Object && json.RootElement.TryGetProperty("error", out var e) ? e : default;
            var text = error.ValueKind switch
            {
                JsonValueKind.String => error.GetString(),
                JsonValueKind.Object when error.TryGetProperty("message", out var message) => message.ToString(),
                _ => ""
            };
            text = Spaces().Replace(text ?? "", " ").Trim();
            return text.Length <= 300 ? text : text[..300] + "…";
        }
        catch (JsonException) { return ""; }
    }

    /// <summary>The JSON of each event in a text/event-stream answer.</summary>
    public static async IAsyncEnumerable<JsonElement> EventsAsync(HttpResponseMessage answer, string provider, [EnumeratorCancellation] CancellationToken ct)
    {
        await using var stream = await answer.Content.ReadAsStreamAsync(ct);
        await foreach (var item in Guarded(SseParser.Create(stream).EnumerateAsync(ct), provider, ct))
            if (item.Data is not ("" or "[DONE]")) yield return Parse(item.Data, provider);
    }

    /// <summary>The JSON on each line of the answer.</summary>
    public static async IAsyncEnumerable<JsonElement> LinesAsync(HttpResponseMessage answer, string provider, [EnumeratorCancellation] CancellationToken ct)
    {
        using var reader = new StreamReader(await answer.Content.ReadAsStreamAsync(ct));
        await foreach (var line in Guarded(Lines(reader, ct), provider, ct))
            if (line.Trim() != "") yield return Parse(line, provider);
    }

    private static async IAsyncEnumerable<string> Lines(StreamReader reader, [EnumeratorCancellation] CancellationToken ct)
    {
        while (await reader.ReadLineAsync(ct) is { } line) yield return line;
    }

    private static async IAsyncEnumerable<T> Guarded<T>(IAsyncEnumerable<T> source, string provider, [EnumeratorCancellation] CancellationToken ct)
    {
        await using var items = source.GetAsyncEnumerator(ct);
        while (true)
        {
            try { if (!await items.MoveNextAsync()) yield break; }
            catch (Exception error) when (error is IOException or HttpRequestException) { throw new ChatProblem(Lost(provider), error); }
            yield return items.Current;
        }
    }

    private static JsonElement Parse(string json, string provider)
    {
        try { return JsonDocument.Parse(json).RootElement; }
        catch (JsonException error) { throw new ChatProblem($"{provider} sent an answer the lab can't read.", error); }
    }

    /// <summary>The value at this path, or an undefined element.</summary>
    public static JsonElement At(this JsonElement from, params ReadOnlySpan<string> path)
    {
        foreach (var name in path)
            if (from.ValueKind != JsonValueKind.Object || !from.TryGetProperty(name, out from)) return default;
        return from;
    }

    public static string? TextAt(this JsonElement from, params ReadOnlySpan<string> path) =>
        from.At(path) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;

    public static IEnumerable<JsonElement> ListAt(this JsonElement from, params ReadOnlySpan<string> path) =>
        from.At(path) is { ValueKind: JsonValueKind.Array } value ? value.EnumerateArray() : [];

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();
}
