using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace AIMRAN_Data_Science_Lab.Services.Agent.Mcp;

/// <summary>How to connect one tool: where to go, what to copy there, and what to do then.</summary>
/// <param name="Existing">What to do when the settings file already has something in it. Null when it isn't a file.</param>
public sealed record ConnectSetup(string Where, string Copy, string Then, string? Existing = null);

/// <summary>Setups go in the person's own settings, never in a project's, because they hold the secret.</summary>
public static class ConnectGuide
{
    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true, NewLine = "\n", Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public static IReadOnlyList<string> Apps { get; } = ["Codex", "OpenCode", "Claude Code", "Cursor", "VS Code", "Another tool"];

    public static ConnectSetup For(string app, string url, string token)
    {
        var bearer = "Bearer " + token;
        return app switch
        {
            "Codex" => new($"Add this at the end of the file {Home}.codex{Slash}config.toml. Create the file if it isn't there.",
                $"""
                [mcp_servers.aimran-lab]
                url = "{url}"
                http_headers = {"{"} Authorization = "{bearer}" {"}"}
                """, "Close Codex and start it again."),
            "OpenCode" => new($"Put this in the file {Home}.config{Slash}opencode{Slash}opencode.json. Create the file if it isn't there.",
                // It would answer a refused secret by asking the lab for a web sign-in, which the lab doesn't have.
                File("mcp", new() { ["type"] = "remote", ["url"] = url, ["oauth"] = false, ["headers"] = Header(bearer) }),
                "Close OpenCode and start it again.", Merge("mcp")),
            "Claude Code" => new("Run this in a terminal.",
                $"claude mcp add --transport http --scope user aimran-lab {url} --header \"Authorization: {bearer}\"",
                "Start Claude Code again. The command /mcp lists the lab."),
            "Cursor" => new($"Put this in the file {Home}.cursor{Slash}mcp.json. Create the file if it isn't there.",
                File("mcpServers", new() { ["url"] = url, ["headers"] = Header(bearer) }),
                "In Cursor's settings, under MCP, check that aimran-lab is on.", Merge("mcpServers")),
            "VS Code" => new("In VS Code, press F1, run “MCP: Open User Configuration”, and put this in the file that opens.",
                File("servers", new() { ["type"] = "http", ["url"] = url, ["headers"] = Header(bearer) }),
                "Save the file, then select Start above aimran-lab. The tools appear in chat, in agent mode.", Merge("servers")),
            _ => new("Add an MCP server of the type “streamable HTTP” with this address and header.",
                $"Address: {url}\nHeader:  Authorization: {bearer}", "Restart the tool if it doesn't show the lab.")
        };
    }

    private static string Home => OperatingSystem.IsWindows() ? @"%USERPROFILE%\" : "~/";
    private static char Slash => Path.DirectorySeparatorChar;
    private static JsonObject Header(string bearer) => new() { ["Authorization"] = bearer };
    private static string File(string section, JsonObject server) =>
        new JsonObject { [section] = new JsonObject { ["aimran-lab"] = server } }.ToJsonString(Indented);
    private static string Merge(string section) =>
        $"If the file already has settings, keep them: copy only the “aimran-lab” part into its “{section}” section, or add the whole section if it has none.";
}
