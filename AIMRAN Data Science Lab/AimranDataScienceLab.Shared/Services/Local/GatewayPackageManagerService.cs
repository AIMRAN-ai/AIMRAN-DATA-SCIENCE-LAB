using AIMRAN_Data_Science_Lab.Services;
using AimranDataScienceLab.Gateway;

namespace AIMRAN_Data_Science_Lab.Services.Local;

/// <summary>
/// Manages Python packages via the Gateway's Python AI Engine, or in a process of the lab's own where the engine refuses.
/// </summary>
internal sealed class GatewayPackageManagerService : IPackageManagerService
{
    private readonly IGatewayManager _gateway;
    private readonly ScriptRunner _scripts;

    public GatewayPackageManagerService(IGatewayManager gateway, ScriptRunner scripts)
    {
        _gateway = gateway;
        _scripts = scripts;
    }

    /// <summary>The offline Windows app manages the packages itself, because its engine refuses to.</summary>
    private bool Itself => _scripts.Has("python");

    public async Task<string?> WhyNotAsync(CancellationToken cancellationToken = default) =>
        !Itself && await LabEdition.IsManagedAsync(_gateway.PythonEngine.CheckHealthAsync, cancellationToken)
            ? "This edition of the lab comes with a fixed set of Python packages, so none can be added or removed." : null;

    public async Task<IReadOnlyList<PackageInfo>> ListPackagesAsync(CancellationToken cancellationToken = default)
    {
        if (Itself) return await _scripts.ListPackagesAsync(cancellationToken);
        var result = await _gateway.PythonEngine.ListPackagesAsync(cancellationToken);
        return result.Packages
            .Select(p => new PackageInfo
            {
                Name = p.Name,
                Version = p.Version,
                Summary = p.Summary,
                LatestVersion = p.LatestVersion
            })
            .ToList();
    }

    public async Task<PackageActionResult> InstallAsync(
        string packageName,
        string? version = null,
        CancellationToken cancellationToken = default)
    {
        if (await WhyNotAsync(cancellationToken) is { } why) return new PackageActionResult { PackageName = packageName, Message = why };
        if (Itself) return await _scripts.InstallAsync(packageName, version, cancellationToken);
        var result = await _gateway.PythonEngine.InstallPackageAsync(packageName, version, cancellationToken);
        return new PackageActionResult
        {
            Success = result.Success,
            PackageName = result.PackageName,
            Message = result.Message
        };
    }

    public async Task<PackageActionResult> UninstallAsync(
        string packageName,
        CancellationToken cancellationToken = default)
    {
        if (await WhyNotAsync(cancellationToken) is { } why) return new PackageActionResult { PackageName = packageName, Message = why };
        if (Itself) return await _scripts.UninstallAsync(packageName, cancellationToken);
        var result = await _gateway.PythonEngine.UninstallPackageAsync(packageName, cancellationToken);
        return new PackageActionResult
        {
            Success = result.Success,
            PackageName = result.PackageName,
            Message = result.Message
        };
    }
}
