namespace AIMRAN_Data_Science_Lab.Services.Agent.Chat;

/// <summary>The pictures in a chat whose provider doesn't say which of its models see. One that doesn't refuses the whole request.</summary>
internal sealed class ChatPictures
{
    private readonly List<Action> _hides = [];
    private bool _refused;

    /// <param name="show">Puts the picture into the chat.</param>
    /// <param name="hide">Takes it out, and says that it isn't seen.</param>
    public void Add(Action show, Action hide)
    {
        if (_refused) { hide(); return; }
        show();
        _hides.Add(hide);
    }

    /// <summary>After a refusal, takes the pictures out, because they may be the reason. False when that can't help.</summary>
    public bool TakeOut(ChatProblem refusal)
    {
        if (_hides.Count == 0 || refusal.Status is not (400 or 413 or 415 or 422)) return false;
        _hides.ForEach(hide => hide());
        _hides.Clear();
        return _refused = true;
    }
}
