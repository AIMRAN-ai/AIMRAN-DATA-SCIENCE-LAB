using AIMRAN_Data_Science_Lab.Services.Local;

namespace AimranDataScienceLab.Shared.Tests;

public class PluginsTests
{
    /// <summary>A computer without Python or Rust is normal for the Windows release. The page must open there.</summary>
    [Fact]
    public async Task A_program_that_is_not_installed_is_a_failure_with_a_reason_and_not_a_crash()
    {
        var (exit, _, said) = await LocalPluginManagerService.RunProcessDetailedAsync("no-such-program-aimran", "list", CancellationToken.None);

        Assert.NotEqual(0, exit);
        Assert.Equal("no-such-program-aimran isn't installed on this computer, or isn't on its PATH.", said);
    }
}
