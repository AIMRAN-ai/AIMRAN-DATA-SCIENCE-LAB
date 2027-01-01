using AIMRAN_Data_Science_Lab.Models.Auth;
using AIMRAN_Data_Science_Lab.Services;

namespace AimranDataScienceLab.Shared.Tests;

/// <summary>Sign-in for one window without the slow password check.</summary>
public sealed class FakeAuth : IAuthService
{
    public AimranUser? User { get; set; }
    public AuthMode Mode => AuthMode.Local;
    public event Action? AuthStateChanged;

    public void SignIn(AimranUser user)
    {
        User = user;
        AuthStateChanged?.Invoke();
    }

    public Task LogoutAsync(CancellationToken ct = default)
    {
        User = null;
        AuthStateChanged?.Invoke();
        return Task.CompletedTask;
    }

    public Task<AimranUser?> GetCurrentUserAsync(CancellationToken ct = default) => Task.FromResult(User);
    public Task<bool> IsInRoleAsync(string role, CancellationToken ct = default) => Task.FromResult(User?.Role == role);
    public Task<AuthResult> LoginAsync(LoginRequest request, CancellationToken ct = default) => throw new NotSupportedException();
    public Task<AuthResult> RegisterAsync(RegisterRequest request, CancellationToken ct = default) => throw new NotSupportedException();
    public Task<AimranUser?> ValidateTokenAsync(string token, CancellationToken ct = default) => throw new NotSupportedException();
}

public sealed class TestClock : TimeProvider
{
    public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;
    public override DateTimeOffset GetUtcNow() => Now;
}
