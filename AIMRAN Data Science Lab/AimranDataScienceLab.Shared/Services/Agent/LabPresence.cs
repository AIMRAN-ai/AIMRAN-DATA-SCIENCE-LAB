using AIMRAN_Data_Science_Lab.Models.Auth;

namespace AIMRAN_Data_Science_Lab.Services.Agent;

/// <summary>The lab windows that are open now. AI can act for a person only while they are signed in to one.</summary>
public sealed class LabPresence(LabCalls calls)
{
    private readonly List<LabWindow> _windows = [];

    public async Task<(LabWindow Window, AimranUser User)?> FindAsync(Guid userId)
    {
        LabWindow[] windows;
        lock (_windows) windows = [.. _windows];
        foreach (var window in windows)
            if (await window.Auth.GetCurrentUserAsync() is { } user && user.UserId == userId) return (window, user);
        return null;
    }

    internal void Add(LabWindow window)
    {
        lock (_windows) _windows.Add(window);
    }

    internal void Remove(LabWindow window)
    {
        lock (_windows) _windows.Remove(window);
    }

    /// <summary>Someone who has left can't mean to approve what was waiting for them.</summary>
    internal async Task LeftAsync(Guid userId)
    {
        if (await FindAsync(userId) is null) calls.CancelWaiting(userId);
    }
}

/// <summary>One open window of the lab, for as long as it is open.</summary>
public sealed class LabWindow : IDisposable
{
    private readonly LabPresence _presence;
    private Guid? _user;

    public LabWindow(LabPresence presence, IAuthService auth, IServiceProvider services)
    {
        _presence = presence;
        Auth = auth;
        Services = services;
        presence.Add(this);
        auth.AuthStateChanged += SignedInOrOut;
        SignedInOrOut();
    }

    internal IAuthService Auth { get; }
    internal IServiceProvider Services { get; }

    private async void SignedInOrOut()
    {
        try
        {
            var before = _user;
            _user = (await Auth.GetCurrentUserAsync())?.UserId;
            if (before is { } left && left != _user) await _presence.LeftAsync(left);
        }
        catch (Exception)
        {
            // The database can't be read. Each call checks the person again before it runs, so nothing gets through.
        }
    }

    public void Dispose()
    {
        Auth.AuthStateChanged -= SignedInOrOut;
        _presence.Remove(this);
        if (_user is { } user) _ = _presence.LeftAsync(user);
    }
}
