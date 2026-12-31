using System.Text.Json;
using AIMRAN_Data_Science_Lab.Models.Auth;
using AIMRAN_Data_Science_Lab.Services.Auth;
using AIMRAN_Data_Science_Lab.Services.Marketplace;
using Microsoft.Extensions.DependencyInjection;

namespace AIMRAN_Data_Science_Lab.Services.Agent;

/// <summary>The only way AI acts in the lab, from the chat panel and from outside tools alike.</summary>
public sealed class LabToolRunner(LabToolCatalog catalog, ToolServers added, LabPresence presence, LabCalls calls, UndoStore undo, LabChanges changes, ActivityLog log, TimeProvider clock)
{
    private const int LongestText = 50_000;
    private const int LargestImage = 2 * 1024 * 1024;

    /// <summary>Runs the tool as this person. Returns early, with a call number, if it takes longer than the patience.</summary>
    public async Task<LabToolResult> CallAsync(LabCaller caller, string name, JsonElement arguments, TimeSpan patience, CancellationToken ct)
    {
        if ((catalog.Find(name) ?? added.Find(caller.UserId, name)) is not { } tool) return LabToolResult.Error($"There is no tool \"{name}\".");
        if (arguments.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null) arguments = JsonDocument.Parse("{}").RootElement;
        if (tool.Problem(arguments) is { } problem) return LabToolResult.Error(problem);

        var values = new LabArguments(tool, arguments);
        try
        {
            var context = await AdmitAsync(caller, tool, values);
            if (tool.Risk == ToolRisk.Blocked) throw new InvalidOperationException($"\"{name}\" can't be done by AI. The person can do it in the lab.");
            if (tool.Answer is not null) return await tool.Answer(context, patience, ct);
            var action = await tool.Prepare(context, ct);

            var call = calls.Open(new LabCall(caller, tool, values, action, clock.GetUtcNow()) { Execute = RunAsync }, tool.Risk == ToolRisk.Ask || action.Ask);
            return call is null
                ? LabToolResult.Error($"{LabCalls.MostWaiting} actions are already waiting for the person. Wait until they answer.")
                : await calls.WaitAsync(call, patience, ct);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            try { log.Refused(caller, tool, values, error.Message); }
            catch (Exception) { /* Nothing ran, so there is nothing that must be on record. */ }
            return LabToolResult.Error(error.Message);
        }
    }

    /// <summary>Checks the person again, because minutes can pass between the question and the approval.</summary>
    private async Task<LabToolResult> RunAsync(LabCall call)
    {
        var context = await AdmitAsync(call.Caller, call.Tool, call.Arguments);
        if (call.Asked)
            await context.Services.GetRequiredService<IAuditService>().LogAsync(new AuditLogEntry
            {
                UserId = context.User.UserId,
                Action = "AiActionApproved",
                Detail = $"{call.Caller.Client}: {call.Summary} ({call.Tool.Name})"
            });
        LabToolResult result;
        if (call.Tool.Risk == ToolRisk.Free) result = await call.Action.Run(context, CancellationToken.None);
        else
        {
            try { result = await RunWithUndoAsync(call, context); }
            finally { changes.Tell(); } // Also when it failed, because part of it may be done.
        }
        if (result.Text.Length > LongestText)
            result = result with { Text = result.Text[..LongestText] + $"\n[Shortened. The full result has {result.Text.Length:N0} characters.]" };
        return result.Image?.Length > LargestImage ? result with { Image = null, Text = result.Text + "\n[The picture is too large to send.]" } : result;
    }

    private async Task<LabToolResult> RunWithUndoAsync(LabCall call, LabToolContext context)
    {
        var scope = undo.Begin(call.Id, context.User.UserId);
        LabToolResult result;
        try { result = await call.Action.Run(context with { Undo = scope }, CancellationToken.None); }
        catch
        {
            scope.Finish(); // What it changed before it failed can still be undone.
            throw;
        }
        try
        {
            return scope.Finish() ? result with { CanUndo = true, Text = result.Text + $"\n[Can be undone: undo with call_id {call.Id}.]" } : result;
        }
        catch (Exception error)
        {
            await scope.RevertAsync();
            throw UndoStore.NotStored(error);
        }
    }

    private async Task<LabToolContext> AdmitAsync(LabCaller caller, LabTool tool, LabArguments arguments)
    {
        if (await presence.FindAsync(caller.UserId) is not var (window, user))
            throw new UnauthorizedAccessException("Open the AIMRAN lab and sign in first. AI can act only while you are signed in.");
        if (user.Role == AimranRoles.Viewer || !RolePermissions.HasPermission(user.Role, tool.Permission))
            throw new UnauthorizedAccessException($"Your role ({user.Role}) doesn't allow \"{tool.Name}\". An administrator can change it.");
        return new LabToolContext(caller, user, window.Services, arguments);
    }
}
