using System.Text.Json;
using AIMRAN_Data_Science_Lab.Models.Auth;

namespace AIMRAN_Data_Science_Lab.Services.Agent;

/// <summary>The only way AI acts in the lab, from the chat panel and from outside tools alike.</summary>
public sealed class LabToolRunner(LabToolCatalog catalog, LabPresence presence, LabCalls calls, TimeProvider clock)
{
    private const int LongestText = 50_000;
    private const int LargestImage = 2 * 1024 * 1024;

    /// <summary>Runs the tool as this person. Returns early, with a call number, if it takes longer than the patience.</summary>
    public async Task<LabToolResult> CallAsync(LabCaller caller, string name, JsonElement arguments, TimeSpan patience, CancellationToken ct)
    {
        if (catalog.Find(name) is not { } tool) return LabToolResult.Error($"There is no tool \"{name}\".");
        if (arguments.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null) arguments = JsonDocument.Parse("{}").RootElement;
        if (ToolParameter.Problem(tool.Parameters, arguments) is { } problem) return LabToolResult.Error(problem);

        try
        {
            var values = new LabArguments(tool.Parameters, arguments);
            var context = await AdmitAsync(caller, tool, values, null);
            if (tool.Risk == ToolRisk.Blocked) return LabToolResult.Error($"\"{name}\" can't be done by AI. The person can do it in the lab.");
            var action = await tool.Prepare(context, ct);

            var call = calls.Open(new LabCall(caller, tool, values, action, clock.GetUtcNow()) { Execute = RunAsync }, tool.Risk == ToolRisk.Ask || action.Ask);
            return call is null
                ? LabToolResult.Error($"{LabCalls.MostWaiting} actions are already waiting for the person. Wait until they answer.")
                : await calls.WaitAsync(call, patience, ct);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            return LabToolResult.Error(error.Message);
        }
    }

    /// <summary>Checks the person again, because minutes can pass between the question and the approval.</summary>
    private async Task<LabToolResult> RunAsync(LabCall call)
    {
        var context = await AdmitAsync(call.Caller, call.Tool, call.Arguments, call.Id);
        var result = await call.Action.Run(context, CancellationToken.None);
        if (result.Text.Length > LongestText)
            result = result with { Text = result.Text[..LongestText] + $"\n[Shortened. The full result has {result.Text.Length:N0} characters.]" };
        return result.Image?.Length > LargestImage ? result with { Image = null, Text = result.Text + "\n[The picture is too large to send.]" } : result;
    }

    private async Task<LabToolContext> AdmitAsync(LabCaller caller, LabTool tool, LabArguments arguments, string? callId)
    {
        if (await presence.FindAsync(caller.UserId) is not var (window, user))
            throw new UnauthorizedAccessException("Open the AIMRAN lab and sign in first. AI can act only while you are signed in.");
        if (user.Role == AimranRoles.Viewer || !RolePermissions.HasPermission(user.Role, tool.Permission))
            throw new UnauthorizedAccessException($"Your role ({user.Role}) doesn't allow \"{tool.Name}\". An administrator can change it.");
        return new LabToolContext(caller, user, window.Services, arguments, callId);
    }
}
