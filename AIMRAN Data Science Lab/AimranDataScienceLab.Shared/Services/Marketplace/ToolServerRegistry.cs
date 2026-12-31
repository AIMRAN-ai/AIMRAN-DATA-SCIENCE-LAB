using System.Text.Json;
using System.Text.RegularExpressions;
using AIMRAN_Data_Science_Lab.Services.Agent.Chat;

namespace AIMRAN_Data_Science_Lab.Services.Marketplace;

/// <summary>A tool server in the registry.</summary>
/// <param name="WhyNot">Why the lab can't use it. Null when there is a setup.</param>
public sealed record ToolServerListing(string Name, string Title, string Version, string Description, string? Page, IReadOnlyList<ToolServerSetup> Setups, string? WhyNot);

/// <summary>
/// The official MCP registry. Anyone can publish there, so an entry is only offered when the lab can start it from the usual
/// package source, at an exact version, with a command that shows all of what happens.
/// </summary>
public sealed partial class ToolServerRegistry(HttpClient http)
{
    private const string Source = "The MCP registry";
    private const string Official = "io.modelcontextprotocol.registry/official";

    public async Task<IReadOnlyList<ToolServerListing>> SearchAsync(string query, CancellationToken ct)
    {
        var address = $"https://registry.modelcontextprotocol.io/v0.1/servers?limit=30&version=latest&search={Uri.EscapeDataString(query.Trim())}";
        var found = await http.ReadAsync(Source, address, ct);
        return [.. found.ListAt("servers").Where(e => e.TextAt("_meta", Official, "status") is null or "active").Select(e => Listing(e.At("server"))).Where(l => l.Name.Length > 0)];
    }

    private static ToolServerListing Listing(JsonElement server)
    {
        var name = server.TextAt("name") ?? "";
        var setups = new List<ToolServerSetup>();
        string? whyNot = null;
        foreach (var entry in server.ListAt("packages").Select(p => (Json: p, Remote: false)).Concat(server.ListAt("remotes").Select(r => (Json: r, Remote: true))))
        {
            try { setups.Add(entry.Remote ? Remote(entry.Json) : Package(entry.Json)); }
            catch (NotSupportedException reason) { whyNot ??= reason.Message; }
        }
        var page = server.TextAt("repository", "url") ?? server.TextAt("websiteUrl");
        return new(name, server.TextAt("title") ?? name.Split('/')[^1], server.TextAt("version") ?? "", server.TextAt("description") ?? "",
            Uri.TryCreate(page, UriKind.Absolute, out var uri) && uri.Scheme == "https" ? page : null, setups,
            setups.Count > 0 ? null : whyNot ?? "It doesn't say how to start it.");
    }

    private static ToolServerSetup Package(JsonElement package)
    {
        var (type, id, version) = (package.TextAt("registryType"), package.TextAt("identifier") ?? "", package.TextAt("version") ?? "");
        var (program, place, home) = type switch
        {
            "npm" => ("npx", "npm", "https://registry.npmjs.org"),
            "pypi" => ("uvx", "PyPI", "https://pypi.org"),
            "oci" => throw new NotSupportedException("It needs Docker, which the lab doesn't use."),
            _ => throw new NotSupportedException($"It comes as a kind of package the lab can't start ({type}).")
        };
        if (package.TextAt("transport", "type") != "stdio") throw new NotSupportedException("It has to be started as a web server first.");
        if (package.TextAt("registryBaseUrl")?.TrimEnd('/') is { } other && other != home) throw new NotSupportedException($"It doesn't come from {place} itself.");
        if (!(type == "npm" ? NpmName() : PyPiName()).IsMatch(id)) throw new NotSupportedException("Its package name isn't valid.");
        if (!ExactVersion().IsMatch(version)) throw new NotSupportedException("It doesn't name an exact version.");
        // Options of npx or uvx could fetch the code from somewhere else.
        if (package.ListAt("runtimeArguments").Any(a => (a.TextAt("value") ?? a.TextAt("name")) is not ("-y" or "--yes")))
            throw new NotSupportedException($"It needs special options for {program}.");

        var fields = new List<ServerField>();
        var arguments = new List<SetupPart>();
        if (type == "npm") arguments.Add(new(null, "-y"));
        arguments.Add(new(null, $"{id}@{version}"));
        foreach (var argument in package.ListAt("packageArguments"))
        {
            var flag = argument.TextAt("type") == "named" ? argument.TextAt("name") : null;
            arguments.Add(new(flag, Text(argument, "arg", flag ?? argument.TextAt("valueHint") ?? "value", fields)));
        }
        return new($"{place} package {id}, version {version}. It runs on this computer.", program, arguments, Settings(package, "environmentVariables", fields), null, false, fields);
    }

    private static ToolServerSetup Remote(JsonElement remote)
    {
        var url = remote.TextAt("url") ?? "";
        if (!url.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) throw new NotSupportedException("Its address isn't secure (https).");
        var fields = new List<ServerField>();
        var address = WithVariables(url, remote, "url", fields);
        var host = Uri.TryCreate(url.Replace("{", "").Replace("}", ""), UriKind.Absolute, out var uri) ? uri.Host : throw new NotSupportedException("Its address isn't valid.");
        return new($"A service at {host}. What the AI sends to its tools goes there.", null, [], Settings(remote, "headers", fields), address, remote.TextAt("type") == "sse", fields);
    }

    private static List<SetupPart> Settings(JsonElement from, string list, List<ServerField> fields)
    {
        var settings = new List<SetupPart>();
        foreach (var setting in from.ListAt(list))
        {
            var name = setting.TextAt("name") ?? "";
            if (!SettingName().IsMatch(name) || settings.Any(s => s.Name == name)) throw new NotSupportedException("One of its settings has a name that isn't valid.");
            if (list == "environmentVariables" && Steering().IsMatch(name)) throw new NotSupportedException($"It changes {name}, which decides what code runs.");
            settings.Add(new(name, Text(setting, "env", name, fields)));
        }
        return settings;
    }

    /// <summary>A fixed value, a value with variables in it, or a field of its own.</summary>
    private static string Text(JsonElement input, string kind, string name, List<ServerField> fields) =>
        input.TextAt("value") is { } value ? WithVariables(value, input, $"{kind}:{name}", fields) : Field(input, $"{kind}:{name}", name, fields);

    private static string WithVariables(string text, JsonElement input, string id, List<ServerField> fields)
    {
        if (input.At("variables") is not { ValueKind: JsonValueKind.Object } variables) return text;
        var marks = variables.EnumerateObject().ToDictionary(v => v.Name, v => Field(v.Value, $"{id}:{v.Name}", v.Name, fields));
        return Braces().Replace(text, match => marks.GetValueOrDefault(match.Groups[1].Value, match.Value));
    }

    private static string Field(JsonElement input, string id, string name, List<ServerField> fields)
    {
        while (fields.Any(f => f.Id == id)) id += "+";
        fields.Add(new(id, name, input.TextAt("description") ?? "", input.At("isRequired").ValueKind == JsonValueKind.True,
            input.At("isSecret").ValueKind == JsonValueKind.True, input.TextAt("default"), [.. input.ListAt("choices").Select(c => c.ToString())]));
        return ToolServerSetup.Mark(id);
    }

    [GeneratedRegex(@"\A(@[a-z0-9~][a-z0-9._~-]*/)?[a-z0-9~][a-z0-9._~-]*\z")]
    private static partial Regex NpmName();

    [GeneratedRegex(@"\A[A-Za-z0-9]([A-Za-z0-9._-]*[A-Za-z0-9])?\z")]
    private static partial Regex PyPiName();

    [GeneratedRegex(@"\A[0-9][0-9A-Za-z.+-]*\z")]
    private static partial Regex ExactVersion();

    [GeneratedRegex(@"\A[A-Za-z_][A-Za-z0-9_-]*\z")]
    private static partial Regex SettingName();

    [GeneratedRegex(@"\A(PATH|PATHEXT|COMSPEC|HOME|USERPROFILE|NODE_OPTIONS|NODE_PATH|LD_.*|DYLD_.*|PYTHON(PATH|HOME|STARTUP)|NPM_CONFIG_.*|UV_.*|PIP_.*)\z", RegexOptions.IgnoreCase)]
    private static partial Regex Steering();

    [GeneratedRegex(@"\{([^{}]+)\}")]
    private static partial Regex Braces();
}
