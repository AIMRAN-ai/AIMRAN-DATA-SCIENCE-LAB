using System.Text.Json;
using System.Text.RegularExpressions;
using AIMRAN_Data_Science_Lab.Services.Agent.Chat;

namespace AIMRAN_Data_Science_Lab.Services.Marketplace;

internal static class MarketplaceHttp
{
    /// <summary>Like a chat provider's, but it may follow redirects: nothing secret is ever sent.</summary>
    public static HttpClient Client()
    {
        var http = ChatHttp.Client(redirects: true);
        http.DefaultRequestHeaders.UserAgent.ParseAdd("aimran-data-science-lab");
        return http;
    }

    public static async Task<JsonElement> ReadAsync(this HttpClient http, string source, string address, CancellationToken ct)
    {
        try { return await http.JsonAsync(source, new(HttpMethod.Get, address), ct); }
        catch (ChatProblem problem) when (problem.Status is { } status)
        {
            throw new ChatProblem(status == 429 ? $"{source} is getting too many requests. Try again in a minute." : $"{source} can't answer right now (error {status}).", problem) { Status = status };
        }
    }
}

/// <param name="Needs">How many other packages it brings along, not counting what those bring.</param>
public sealed record PyPiPackage(string Name, string Version, string Summary, string Author, string License, string Page, int Needs);

/// <summary>PyPI. It has no search that programs may use, so a package is looked up by its exact name.</summary>
public sealed partial class PythonPackageIndex(HttpClient http)
{
    public async Task<PyPiPackage?> FindAsync(string name, CancellationToken ct)
    {
        name = name.Trim();
        if (!IsName(name)) return null;
        JsonElement info;
        try { info = (await http.ReadAsync("PyPI", $"https://pypi.org/pypi/{name}/json", ct)).At("info"); }
        catch (ChatProblem problem) when (problem.Status is 404) { return null; }
        string First(params string[] keys) => keys.Select(k => info.TextAt(k)).FirstOrDefault(v => !string.IsNullOrWhiteSpace(v)) ?? "";
        var license = First("license_expression", "license");
        return new(First("name"), First("version"), First("summary"), First("author", "author_email", "maintainer", "maintainer_email"),
            license.Length is 0 or > 80 ? "" : license, $"https://pypi.org/project/{First("name")}/",
            info.ListAt("requires_dist").Count(r => r.GetString()?.Contains("extra ==") == false));
    }

    /// <summary>Only a plain name. Anything else could make pip fetch from another place.</summary>
    public static bool IsName(string name) => Name().IsMatch(name);

    [GeneratedRegex(@"\A[A-Za-z0-9]([A-Za-z0-9._-]{0,98}[A-Za-z0-9])?\z")]
    private static partial Regex Name();
}

public sealed record EditorExtension(string Name, string Version, string Publisher, string Description, string Page);

/// <summary>Open VSX, where editors like VS Code get their extensions. The lab's editor can't run them, so they are only listed.</summary>
public sealed class OpenVsx(HttpClient http)
{
    public async Task<IReadOnlyList<EditorExtension>> SearchAsync(string query, CancellationToken ct)
    {
        var found = await http.ReadAsync("Open VSX", $"https://open-vsx.org/api/-/search?size=30&query={Uri.EscapeDataString(query.Trim())}", ct);
        return [.. from e in found.ListAt("extensions")
                   let space = e.TextAt("namespace") let name = e.TextAt("name")
                   where space is not null && name is not null
                   select new EditorExtension(e.TextAt("displayName") ?? name, e.TextAt("version") ?? "", space, e.TextAt("description") ?? "",
                       $"https://open-vsx.org/extension/{Uri.EscapeDataString(space)}/{Uri.EscapeDataString(name)}")];
    }
}
