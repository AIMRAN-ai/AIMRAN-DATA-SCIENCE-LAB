namespace AIMRAN_Data_Science_Lab.Services.Agent;

public enum LabCallState { Waiting, Running, Done, Failed, Denied, Expired, Cancelled }

/// <summary>One call of a tool. Approving it starts this call and nothing else.</summary>
public sealed class LabCall
{
    internal LabCall(LabCaller caller, LabTool tool, LabArguments arguments, LabAction action, DateTimeOffset now) =>
        (Caller, Tool, Arguments, Action, CreatedAt) = (caller, tool, arguments, action, now);

    public string Id { get; } = Guid.NewGuid().ToString("N")[..12];
    public LabCaller Caller { get; }
    public LabTool Tool { get; }
    public LabArguments Arguments { get; }
    public string Summary => Action.Summary;
    public DateTimeOffset CreatedAt { get; }
    public LabCallState State { get; internal set; } = LabCallState.Waiting;
    /// <summary>True when the person had to approve it.</summary>
    public bool Asked { get; internal set; }
    public LabToolResult? Result { get; internal set; }

    internal LabAction Action { get; }
    internal DateTimeOffset FinishedAt { get; set; }
    internal Func<LabCall, Task<LabToolResult>> Execute { get; init; } = null!;
    internal TaskCompletionSource Finished { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
}

/// <summary>Calls that wait for the person, run, or ended a short while ago.</summary>
public sealed class LabCalls(TimeProvider clock, ActivityLog log)
{
    public const int MostWaiting = 5;
    private static readonly TimeSpan AnswerWithin = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan KeepFor = TimeSpan.FromMinutes(30);
    private readonly Dictionary<string, LabCall> _calls = [];

    /// <summary>Something changed for this person.</summary>
    public event Action<Guid>? Changed;

    public IReadOnlyList<LabCall> WaitingFor(Guid userId)
    {
        lock (_calls)
        {
            Tidy();
            return [.. _calls.Values.Where(c => c.Caller.UserId == userId && c.State == LabCallState.Waiting).OrderBy(c => c.CreatedAt)];
        }
    }

    /// <summary>The person's answer. Only the lab's window calls this. False when the call no longer waits or isn't theirs.</summary>
    public bool Decide(Guid userId, string callId, bool approve)
    {
        LabCall? call;
        lock (_calls)
        {
            Tidy();
            if (!_calls.TryGetValue(callId, out call) || call.Caller.UserId != userId || call.State != LabCallState.Waiting) return false;
            if (approve)
            {
                log.Approved(call.Id); // If this fails, the call goes on waiting.
                call.State = LabCallState.Running;
            }
            else End(call, LabCallState.Denied, LabToolResult.Error("The person denied this. Don't try it again unless they ask for it."));
        }
        if (approve) _ = RunAsync(call);
        Changed?.Invoke(userId);
        return true;
    }

    /// <summary>What became of an earlier call, after waiting a while for it to end.</summary>
    public async Task<LabToolResult> StatusAsync(LabCaller caller, string callId, TimeSpan patience, CancellationToken ct)
    {
        LabCall? call;
        lock (_calls)
        {
            Tidy();
            _calls.TryGetValue(callId, out call);
        }
        if (call is null || call.Caller.UserId != caller.UserId || call.Caller.Channel != caller.Channel)
            return LabToolResult.Error($"There is no call {callId}. Results are kept for 30 minutes.");
        return await WaitAsync(call, patience, ct);
    }

    /// <summary>Starts a call or puts it in front of the person. The same call sent again joins the one that is still open.</summary>
    internal LabCall? Open(LabCall call, bool ask)
    {
        lock (_calls)
        {
            Tidy();
            var open = _calls.Values.Where(c => c.Caller.UserId == call.Caller.UserId && c.Caller.Channel == call.Caller.Channel && !c.Finished.Task.IsCompleted).ToList();
            if (open.FirstOrDefault(c => c.Tool.Name == call.Tool.Name && c.Arguments.Json == call.Arguments.Json) is { } same) return same;
            if (ask && open.Count(c => c.State == LabCallState.Waiting) >= MostWaiting) return null;
            call.Asked = ask;
            if (!ask) call.State = LabCallState.Running;
            log.Opened(call); // If this fails, so does the call: nothing runs without a record.
            _calls[call.Id] = call;
        }
        if (!ask) _ = RunAsync(call);
        Changed?.Invoke(call.Caller.UserId);
        return call;
    }

    internal async Task<LabToolResult> WaitAsync(LabCall call, TimeSpan patience, CancellationToken ct)
    {
        try { await call.Finished.Task.WaitAsync(patience, ct); }
        catch (TimeoutException) { }
        lock (_calls)
        {
            Tidy();
            return call.Result ?? new LabToolResult(call.State == LabCallState.Waiting
                ? $"Not done yet: the person must approve this in the AIMRAN lab window. Use call_status with call_id {call.Id} to get the result."
                : $"Still running. Use call_status with call_id {call.Id} to get the result.");
        }
    }

    internal void CancelWaiting(Guid userId)
    {
        lock (_calls)
        {
            foreach (var call in _calls.Values.Where(c => c.Caller.UserId == userId && c.State == LabCallState.Waiting))
                End(call, LabCallState.Cancelled, LabToolResult.Error("The person signed out or closed the lab before answering, so this didn't run."));
        }
        Changed?.Invoke(userId);
    }

    /// <summary>For a chat the person stopped: its questions go away with it.</summary>
    internal void CancelWaiting(Guid userId, string channel)
    {
        lock (_calls)
        {
            foreach (var call in _calls.Values.Where(c => c.Caller.UserId == userId && c.Caller.Channel == channel && c.State == LabCallState.Waiting))
                End(call, LabCallState.Cancelled, LabToolResult.Error("The person stopped the chat before answering, so this didn't run."));
        }
        Changed?.Invoke(userId);
    }

    private async Task RunAsync(LabCall call)
    {
        LabToolResult result;
        try { result = await Task.Run(() => call.Execute(call)); }
        catch (OperationCanceledException) { result = LabToolResult.Error("This was stopped before it finished."); }
        catch (Exception error) { result = LabToolResult.Error(error.Message); }
        lock (_calls) End(call, result.IsError ? LabCallState.Failed : LabCallState.Done, result);
        Changed?.Invoke(call.Caller.UserId);
    }

    private void End(LabCall call, LabCallState state, LabToolResult result)
    {
        (call.State, call.Result, call.FinishedAt) = (state, result with { CallId = call.Id }, clock.GetUtcNow());
        call.Finished.TrySetResult();
        try { log.Ended(call); }
        catch (Exception) { /* The call has ended whatever the log says. The next start closes the entry. */ }
    }

    private void Tidy()
    {
        var now = clock.GetUtcNow();
        foreach (var call in _calls.Values.ToList())
        {
            if (call.State == LabCallState.Waiting && now - call.CreatedAt >= AnswerWithin)
                End(call, LabCallState.Expired, LabToolResult.Error("Nobody answered within ten minutes, so this didn't run."));
            else if (call.Finished.Task.IsCompleted && now - call.FinishedAt >= KeepFor)
                _calls.Remove(call.Id);
        }
    }
}
