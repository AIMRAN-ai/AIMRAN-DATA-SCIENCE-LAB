namespace AIMRAN_Data_Science_Lab.Services.Agent;

/// <summary>Tells open pages that AI changed something in the lab, or that a change was undone.</summary>
public sealed class LabChanges
{
    public event Action? Happened;

    internal void Tell() => Happened?.Invoke();
}
