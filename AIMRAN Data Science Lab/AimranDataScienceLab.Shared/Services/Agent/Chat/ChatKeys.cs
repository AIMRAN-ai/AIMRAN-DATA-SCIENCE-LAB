using System.Text.Json;

namespace AIMRAN_Data_Science_Lab.Services.Agent.Chat;

/// <summary>Each person's own provider keys, and the model they chose last.</summary>
public sealed class ChatKeys(ISecretStore secrets)
{
    private sealed record Choice(string Provider, ChatModel Model);

    public Task<string?> GetAsync(Guid user, string provider) => secrets.GetAsync(Key(user, provider));

    public Task SaveAsync(Guid user, string provider, string key)
    {
        key = key.Trim();
        // A key goes into a request header, which can't hold anything else.
        if (key.Length == 0 || key.Any(c => c is <= ' ' or > '~')) throw new ChatProblem("That doesn't look like a key. Copy it again, without spaces.");
        return secrets.SetAsync(Key(user, provider), key);
    }

    public Task RemoveAsync(Guid user, string provider) => secrets.DeleteAsync(Key(user, provider));

    public Task ChooseAsync(Guid user, string provider, ChatModel model) =>
        secrets.SetAsync($"ai-chat/{user}/choice", JsonSerializer.Serialize(new Choice(provider, model)));

    public async Task<(string Provider, ChatModel Model)?> ChoiceAsync(Guid user)
    {
        try
        {
            return await secrets.GetAsync($"ai-chat/{user}/choice") is { } json && JsonSerializer.Deserialize<Choice>(json) is { } choice
                ? (choice.Provider, choice.Model) : null;
        }
        catch (JsonException) { return null; }
    }

    private static string Key(Guid user, string provider) => $"ai-chat/{user}/key/{provider}";
}
