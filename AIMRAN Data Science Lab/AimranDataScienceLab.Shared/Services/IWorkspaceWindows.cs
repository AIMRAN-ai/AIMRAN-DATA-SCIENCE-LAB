namespace AIMRAN_Data_Science_Lab.Services;

/// <summary>
/// Desktop-only host for detached workspace groups. The caller transfers its
/// documents after a readiness handshake with the second workspace.
/// </summary>
public interface IWorkspaceWindows
{
    Task<bool> OpenAsync(string token);
    Task<bool> IsOpenAsync(string token);
    Task<bool> CloseAsync(string token);
}
