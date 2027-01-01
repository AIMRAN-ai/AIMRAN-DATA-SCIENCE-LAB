namespace AIMRAN_Data_Science_Lab.Services.Agent;

/// <summary>Every tool there is.</summary>
public sealed class LabToolCatalog(IEnumerable<LabTool> tools)
{
    private readonly Dictionary<string, LabTool> _tools = tools.ToDictionary(t => t.Name);

    /// <summary>What AI is told about. Blocked tools are left out, but calling one still gets the reason.</summary>
    public IEnumerable<LabTool> Offered => _tools.Values.Where(t => t.Risk != ToolRisk.Blocked).OrderBy(t => t.Name, StringComparer.Ordinal);

    public LabTool? Find(string name) => _tools.GetValueOrDefault(name);
}
