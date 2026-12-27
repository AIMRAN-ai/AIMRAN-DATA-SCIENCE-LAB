using System.Collections.Concurrent;
using System.Security.Cryptography;
using AIMRAN_Data_Science_Lab.Models.Auth;

namespace AIMRAN_Data_Science_Lab.Services.Auth;

// A short-lived opaque handle, transported only by the server-side .NET client.
// The registry is process-local. A detached connection never becomes another user's session.
public sealed class CollaborationSession : IDisposable
{
    private static readonly ConcurrentDictionary<string, CollaborationSession> Sessions = new();
    private readonly IAuthService _auth;
    private string? _key;
    private CancellationTokenSource? _lifetime;

    public CollaborationSession(IAuthService auth)
    {
        _auth = auth;
        auth.AuthStateChanged += Revoke;
    }

    public async Task<string?> IssueAsync(Uri endpoint)
    {
        if (!endpoint.IsLoopback || endpoint.Scheme is not ("http" or "https")) return null;
        var member = await MemberAsync();
        if (member is null) return null;
        if (_key is null)
        {
            _key = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            _lifetime = new();
            Sessions[_key] = this;
        }
        return _key;
    }

    private async Task<AimranUser?> MemberAsync()
    {
        var user = await _auth.GetCurrentUserAsync();
        return user is null || user.Role == AimranRoles.Viewer ? null : user;
    }

    public static async Task<(AimranUser? User, CancellationToken End)> ResolveAsync(string? key)
    {
        if (key?.Length != 64 || !Sessions.TryGetValue(key, out var session)
            || session._lifetime is not { } lifetime) return default;
        var user = await session.MemberAsync();
        return lifetime.IsCancellationRequested || key != session._key ? default : (user,lifetime.Token);
    }

    private void Revoke()
    {
        if (_key is not null) Sessions.TryRemove(_key, out _);
        _key = null;
        _lifetime?.Cancel();
        _lifetime = null;
    }

    public void Dispose()
    {
        _auth.AuthStateChanged -= Revoke;
        Revoke();
    }
}
