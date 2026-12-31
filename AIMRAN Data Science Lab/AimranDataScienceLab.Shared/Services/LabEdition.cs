using AimranDataScienceLab.Gateway;

namespace AIMRAN_Data_Science_Lab.Services;

/// <summary>What the engines of this edition refuse to do. Only an engine knows it, so it is asked.</summary>
internal static class LabEdition
{
    /// <summary>
    /// True when the engine refuses scripts and package changes. False when it doesn't answer soon, for example while it trains:
    /// then the work itself says what is wrong.
    /// </summary>
    public static async Task<bool> IsManagedAsync(Func<CancellationToken, Task<EngineHealthStatus>> check, CancellationToken ct)
    {
        if (RuntimeMonitor.Isolated) return true;
        using var patience = CancellationTokenSource.CreateLinkedTokenSource(ct);
        patience.CancelAfter(TimeSpan.FromSeconds(3));
        try { return (await check(patience.Token)).Managed; }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return false; }
    }
}
