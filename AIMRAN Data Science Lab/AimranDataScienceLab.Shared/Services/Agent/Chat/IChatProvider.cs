namespace AIMRAN_Data_Science_Lab.Services.Agent.Chat;

/// <param name="SentTo">Where this model's messages go, when that differs from the provider's other models.</param>
/// <param name="SeesPictures">Null when the provider doesn't say.</param>
public sealed record ChatModel(string Id, string Name, string? SentTo = null, int? Context = null, int? MostOutput = null, bool? SeesPictures = null);

public sealed record ChatToolCall(string Id, string Name, string Arguments);

/// <param name="Image">A picture, as PNG.</param>
public sealed record ChatToolAnswer(ChatToolCall Call, string Text, bool IsError, byte[]? Image = null);

/// <param name="Problem">Why the reply ended early, for the person. Its calls are not run then.</param>
public sealed record ChatReply(IReadOnlyList<ChatToolCall> Calls, string? Problem = null);

/// <summary>Something went wrong that the person can read about and act on.</summary>
public sealed class ChatProblem(string message, Exception? cause = null) : Exception(message, cause)
{
    /// <summary>The HTTP status of a refusal.</summary>
    public int? Status { get; internal set; }
}

public interface IChatProvider
{
    string Id { get; }
    string Name { get; }
    /// <summary>Where the person gets a key. Null when none is needed.</summary>
    string? KeyPage { get; }
    /// <summary>Who receives the messages. Null when they stay on this computer.</summary>
    string? SentTo { get; }
    Task<IReadOnlyList<ChatModel>> ModelsAsync(string? key, CancellationToken ct);
    IChatConversation Start(ChatModel model, string? key, string instructions, IReadOnlyList<LabTool> tools);
}

/// <summary>
/// One chat, kept in the provider's own format, because what a model sent must go back to it unchanged.
/// A reply that failed, was stopped or was cut off in the middle of a tool call is not kept.
/// </summary>
public interface IChatConversation
{
    void Say(string text);
    /// <summary>Answers every call of the last reply.</summary>
    void Answer(IReadOnlyList<ChatToolAnswer> answers);
    Task<ChatReply> ReplyAsync(Action<string> onText, CancellationToken ct);
}
