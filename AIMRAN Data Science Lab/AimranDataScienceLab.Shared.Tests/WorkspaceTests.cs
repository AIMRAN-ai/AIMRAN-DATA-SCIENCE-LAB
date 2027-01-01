using AIMRAN_Data_Science_Lab.Services;

namespace AimranDataScienceLab.Shared.Tests;

public sealed class WorkspaceTests : IDisposable
{
    private readonly TempFolder _folder = new();
    private readonly LabWorkspace _workspace;
    public WorkspaceTests() => _workspace = new LabWorkspace(_folder["work"]);
    public void Dispose() => _folder.Dispose();

    [Fact]
    public void Finds_files_inside()
    {
        Assert.Equal(Path.Combine(_workspace.Root, "notes", "a.md"), _workspace.Resolve("notes/a.md"));
        Assert.Equal(Path.Combine(_workspace.Root, "a.md"), _workspace.Resolve("notes/../a.md"));
        Assert.Equal(Path.Combine(_workspace.Root, "a.md"), _workspace.Resolve(Path.Combine(_workspace.Root, "a.md")));
        Assert.Equal("notes/a.md", _workspace.Relative(_workspace.Resolve("notes/a.md")));
        Assert.Equal(_workspace.Root, _workspace.Resolve("."));
    }

    [Theory]
    [InlineData("../secret.txt")]
    [InlineData("notes/../../secret.txt")]
    [InlineData("/etc/passwd")]
    [InlineData("../work-other/a.txt")]
    [InlineData("")]
    [InlineData("a\0b")]
    public void Refuses_paths_outside(string path) =>
        Assert.Throws<WorkspaceException>(() => _workspace.Resolve(path));

    [Fact]
    public void Refuses_a_link_that_leaves_the_folder()
    {
        _folder.Write("outside/secret.txt", "x");
        Directory.CreateSymbolicLink(Path.Combine(_workspace.Root, "door"), _folder["outside"]);
        File.CreateSymbolicLink(Path.Combine(_workspace.Root, "note.txt"), _folder["outside/secret.txt"]);
        Assert.Throws<WorkspaceException>(() => _workspace.Resolve("door/secret.txt"));
        Assert.Throws<WorkspaceException>(() => _workspace.Resolve("door/new.txt"));
        Assert.Throws<WorkspaceException>(() => _workspace.Resolve("note.txt"));
    }

    [Theory]
    [InlineData(".env")]
    [InlineData("app/.env.local")]
    [InlineData("id_rsa")]
    [InlineData("server.pem")]
    [InlineData("CERT.PFX")]
    [InlineData(".git/config")]
    [InlineData("sub/.ssh/known_hosts")]
    [InlineData("lab.db")]
    [InlineData("lab.db-wal")]
    [InlineData("data.sqlite3")]
    public void Refuses_protected_names(string path)
    {
        var error = Assert.Throws<WorkspaceException>(() => _workspace.Resolve(path));
        Assert.Contains("protected", error.Message);
    }

    [Theory]
    [InlineData("environment.txt")]
    [InlineData("keyboard.csv")]
    [InlineData(".github/readme.md")]
    public void Allows_ordinary_names(string path) => _workspace.Resolve(path);

    [Theory]
    [InlineData("a.txt:hidden")]
    [InlineData("CON")]
    [InlineData("notes/nul.txt")]
    [InlineData("trailing.")]
    [InlineData("trailing ")]
    public void Refuses_names_windows_treats_specially(string path) =>
        Assert.Throws<WorkspaceException>(() => _workspace.Resolve(path));

    [Fact]
    public void New_files_never_reuse_a_name()
    {
        var first = _workspace.NewFile("datasets", "Sales: 2026/Q1?", ".csv");
        Assert.Equal("datasets/Sales 2026 Q1.csv", _workspace.Relative(first));
        File.WriteAllText(first, "x");
        Assert.Equal("datasets/Sales 2026 Q1 2.csv", _workspace.Relative(_workspace.NewFile("datasets", "Sales: 2026/Q1?", ".csv")));
        Assert.Equal("charts/file.png", _workspace.Relative(_workspace.NewFile("charts", "../..", ".png")));
    }

    [Fact]
    public void Two_new_files_asked_for_at_once_get_different_names()
    {
        var first = _workspace.NewFile("datasets", "a", ".csv");
        Assert.NotEqual(first, _workspace.NewFile("datasets", "a", ".csv"));
        File.WriteAllText(first, "x");
        _workspace.Discard(first);
        Assert.False(File.Exists(first));
        Assert.Equal(first, _workspace.NewFile("datasets", "a", ".csv"));
    }

    [Theory]
    [InlineData("GIT~1/config")]
    [InlineData("ENV~1")]
    public void Refuses_short_names_that_hide_protected_ones(string path) =>
        Assert.Throws<WorkspaceException>(() => _workspace.Resolve(path));

    [Fact]
    public void New_files_get_a_usable_name_when_the_wanted_one_is_not()
    {
        Assert.Equal("datasets/file CON.csv", _workspace.Relative(_workspace.NewFile("datasets", "CON", ".csv")));
        Assert.Equal("datasets/file id_rsa.csv", _workspace.Relative(_workspace.NewFile("datasets", "id_rsa", ".csv")));
    }
}
