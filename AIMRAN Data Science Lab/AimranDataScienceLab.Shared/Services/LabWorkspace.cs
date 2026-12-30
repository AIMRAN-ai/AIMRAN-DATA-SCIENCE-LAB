using System.IO.Enumeration;
using System.Text.RegularExpressions;
using AIMRAN_Data_Science_Lab.Models;

namespace AIMRAN_Data_Science_Lab.Services;

/// <summary>A path that the lab won't open. The message says why.</summary>
public sealed class WorkspaceException(string message) : Exception(message);

/// <summary>
/// The one folder that AI and the engines may work in. Everything they open goes through
/// <see cref="Resolve"/>, which refuses paths and links that leave the folder and files that hold secrets.
/// </summary>
public sealed partial class LabWorkspace
{
    private static readonly StringComparison PathCase =
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    private static readonly string[] Protected =
    [
        ".env*", ".git", ".ssh", ".secrets*", ".npmrc", ".pypirc", "credentials", "credentials.*",
        "id_rsa*", "id_ed25519*", "id_ecdsa*", "*.pem", "*.key", "*.pfx", "*.p12", "*.kdbx",
        "*.db", "*.db-*", "*.sqlite", "*.sqlite3", "*.sqlite-*", "*.sqlite3-*"
    ];

    // Names given out by NewFile, so two imports running at once can't pick the same one.
    private readonly HashSet<string> _taken = new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

    public LabWorkspace(string? root = null)
    {
        var folder = Directory.CreateDirectory(string.IsNullOrWhiteSpace(root) ? DefaultRoot() : root);
        Root = Path.TrimEndingDirectorySeparator(folder.ResolveLinkTarget(returnFinalTarget: true)?.FullName ?? folder.FullName);
    }

    public string Root { get; }

    /// <summary>The full path of a file or folder inside the workspace. It doesn't have to exist yet.</summary>
    public string Resolve(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) throw new WorkspaceException("Give a file or folder path.");
        if (path.Contains('\0')) throw new WorkspaceException("That path contains a character that isn't allowed.");

        // Models often write Windows paths, whatever the lab runs on.
        var given = path.Replace('\\', '/');
        if (Path.IsPathRooted(path) || given is [_, ':', ..])
        {
            var root = Root.Replace('\\', '/');
            if (given.TrimEnd('/').Equals(root, PathCase)) return Root;
            if (!given.StartsWith(root + "/", PathCase)) throw Outside(path);
            given = given[(root.Length + 1)..];
        }
        if (given.Split('/').Any(name => name is not ("" or "." or "..") && IsSpecial(name)))
            throw new WorkspaceException($"\"{path}\" uses a name that Windows treats specially. Use a plain file name.");

        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(given, Root));
        if (full.Equals(Root, PathCase)) return Root;
        if (!full.StartsWith(Root + Path.DirectorySeparatorChar, PathCase)) throw Outside(path);

        var current = Root;
        foreach (var name in full[(Root.Length + 1)..].Split(Path.DirectorySeparatorChar))
        {
            if (IsProtected(name))
                throw new WorkspaceException($"\"{name}\" is protected, because files like it hold passwords, keys or the lab's own data.");
            current = Path.Combine(current, name);
            if (new FileInfo(current).LinkTarget is not null)
                throw new WorkspaceException($"\"{name}\" is a link to another place, so it can't be used here.");
        }
        return full;
    }

    /// <summary>True when the lab may use this path where it is.</summary>
    public bool Contains(string path)
    {
        try
        {
            Resolve(path);
            return true;
        }
        catch (WorkspaceException)
        {
            return false;
        }
    }

    /// <summary>The dataset's file for the Python engine to open, or an error that says why it can't.</summary>
    public string FileOf(Dataset dataset)
    {
        if (RuntimeMonitor.Isolated)
            throw new WorkspaceException("The engines run isolated on this computer, so they can't open or save files in the lab's folder.");
        if (!Contains(dataset.FilePath))
            throw new WorkspaceException($"{dataset.Name} is stored outside the lab's folder ({dataset.FilePath}). Import it again to use it.");
        if (!File.Exists(dataset.FilePath))
            throw new WorkspaceException($"The file of {dataset.Name} is no longer there: {dataset.FilePath}");
        return dataset.FilePath;
    }

    /// <summary>The path as people and AI see it: relative to the workspace, with forward slashes.</summary>
    public string Relative(string fullPath) => Path.GetRelativePath(Root, fullPath).Replace('\\', '/');

    /// <summary>
    /// A path for a new file with a tidy version of the name. Never one that exists or was already given out.
    /// Call <see cref="Discard"/> if the file isn't kept.
    /// </summary>
    public string NewFile(string folder, string name, string extension)
    {
        var tidy = Regex.Replace(Unsafe().Replace(name, " "), @"\s+", " ").Trim(' ', '.');
        if (tidy.Length > 80) tidy = tidy[..80].TrimEnd(' ', '.');
        if (tidy.Length == 0) tidy = "file";
        else if (IsProtected(tidy + extension) || IsSpecial(tidy + extension)) tidy = "file " + tidy;

        var parent = Resolve(folder);
        Directory.CreateDirectory(parent);
        lock (_taken)
        {
            for (var n = 1; ; n++)
            {
                var path = Path.Combine(parent, (n == 1 ? tidy : $"{tidy} {n}") + extension);
                if (!Path.Exists(path) && _taken.Add(path)) return path;
            }
        }
    }

    /// <summary>Gives up a file from <see cref="NewFile"/>: removes it and frees its name.</summary>
    public void Discard(string path)
    {
        lock (_taken)
        {
            if (!_taken.Remove(path)) return;
            File.Delete(path);
        }
    }

    public static bool IsProtected(string name) =>
        Protected.Any(pattern => FileSystemName.MatchesSimpleExpression(pattern, name, ignoreCase: true));

    /// <summary>
    /// Names that Windows opens as something else: devices, other streams of a file, short names such as
    /// GIT~1 for .git, and names whose last dots or spaces are dropped.
    /// </summary>
    private static bool IsSpecial(string name) =>
        name.Contains(':') || name[^1] is '.' or ' ' || Device().IsMatch(name) || ShortName().IsMatch(name);

    private WorkspaceException Outside(string path) =>
        new($"\"{path}\" is outside the lab's folder ({Root}). Only files inside it can be used.");

    private static string DefaultRoot()
    {
        if (Environment.GetEnvironmentVariable("AIMRAN_WORKSPACE") is { Length: > 0 } chosen) return chosen;

        // The portable build keeps its data beside the program.
        if (Path.GetDirectoryName(Environment.ProcessPath) is { } program &&
            File.Exists(Path.Combine(program, "engines", ".portable")))
            return Path.Combine(program, "Data");

        var documents = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments, Environment.SpecialFolderOption.DoNotVerify);
        return Path.Combine(documents.Length > 0 ? documents : Directory.GetCurrentDirectory(), "AIMRAN Lab");
    }

    [GeneratedRegex(@"[\x00-\x1f<>:""/\\|?*~]+")]
    private static partial Regex Unsafe();

    [GeneratedRegex(@"^(con|prn|aux|nul|conin\$|conout\$|(com|lpt)[0-9\u00b9\u00b2\u00b3])\s*(\..*)?$", RegexOptions.IgnoreCase)]
    private static partial Regex Device();

    [GeneratedRegex(@"^[^.]{1,6}~\d+(\.[^.]{0,3})?$")]
    private static partial Regex ShortName();
}
