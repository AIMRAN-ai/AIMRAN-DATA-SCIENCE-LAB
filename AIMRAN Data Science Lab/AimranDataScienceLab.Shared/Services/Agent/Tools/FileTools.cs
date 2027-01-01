using System.Text;
using AIMRAN_Data_Science_Lab.Models.Auth;

namespace AIMRAN_Data_Science_Lab.Services.Agent;

internal static class FileTools
{
    private const int MostFiles = 200;
    private const long LargestText = 5 * 1024 * 1024;
    private static readonly ToolParameter FilePath = new("path", ToolType.Text, "The file's path in the lab's folder, such as notes/plan.md.", Required: true);

    public static readonly LabTool[] All =
    [
        new("file_list", "List files", "Lists the files in the lab's folder. Protected files, such as keys, are left out.",
            [new("folder", ToolType.Text, "Only this folder and what is in it.")], AimranPermission.ViewDatasets, ToolRisk.Free,
            LabTools.Read("List files", (context, ct) => Task.Run(() =>
            {
                var workspace = context.Get<LabWorkspace>();
                var files = Files(workspace, context.Arguments.Text("folder")).Take(MostFiles + 1).ToList();
                return LabTools.Json(new
                {
                    Files = files.Take(MostFiles).Select(f => new { Path = workspace.Relative(f.FullName), Bytes = f.Length }),
                    More = files.Count > MostFiles ? "There are more files. Name a folder to see them." : null
                });
            }, ct))),

        new("file_read", "Read a file", "Reads a text file in the lab's folder. Use dataset_preview for data.",
            [FilePath, new("from_line", ToolType.Integer, "The first line, counted from 1.", Min: 1), new("lines", ToolType.Integer, "How many lines. 500 if left out.", Min: 1, Max: 2000)],
            AimranPermission.ViewDatasets, ToolRisk.Free,
            (context, _) =>
            {
                var (workspace, path) = Existing(context);
                return Task.FromResult(new LabAction($"Read {workspace.Relative(path)}", async (running, ct) =>
                {
                    var from = running.Arguments.Whole("from_line") ?? 1;
                    var all = (await TextAsync(workspace, path, ct)).ReplaceLineEndings("\n").Split('\n');
                    var lines = all.Skip(from - 1).Take(running.Arguments.Whole("lines") ?? 500).ToList();
                    return new LabToolResult($"[{workspace.Relative(path)}, lines {from} to {from + lines.Count - 1} of {all.Length}]\n{string.Join('\n', lines)}");
                }));
            }),

        new("file_search", "Search files", "Finds text in the lab's files, ignoring capitals.",
            [new("text", ToolType.Text, "The text to find.", Required: true), new("folder", ToolType.Text, "Only this folder and what is in it.")], AimranPermission.ViewDatasets, ToolRisk.Free,
            LabTools.Read("Search the files", (context, ct) => Task.Run(async () =>
            {
                var workspace = context.Get<LabWorkspace>();
                var text = context.Arguments.Text("text")!;
                if (text.Length == 0) return LabToolResult.Error("Give the text to find.");
                var found = new List<string>();
                foreach (var file in Files(workspace, context.Arguments.Text("folder")).Where(f => f.Length <= LargestText))
                {
                    ct.ThrowIfCancellationRequested();
                    string content;
                    try { content = await TextAsync(workspace, file.FullName, ct); }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException) { continue; }
                    var number = 0;
                    foreach (var line in content.Split('\n'))
                    {
                        number++;
                        if (!line.Contains(text, StringComparison.OrdinalIgnoreCase)) continue;
                        var shown = line.Trim();
                        found.Add($"{workspace.Relative(file.FullName)}:{number}: {(shown.Length > 300 ? shown[..300] + "…" : shown)}");
                        if (found.Count == 100) return new LabToolResult(string.Join('\n', found) + "\n[Only the first 100 matches are shown.]");
                    }
                }
                return new LabToolResult(found.Count == 0 ? "Nothing found." : string.Join('\n', found));
            }, ct))),

        new("file_write", "Write a file", "Writes a text file in the lab's folder, replacing what was there. Can be undone.",
            [FilePath, new("content", ToolType.Text, "The whole new content.", Required: true)], AimranPermission.ImportDataset, ToolRisk.Undoable,
            (context, _) =>
            {
                var workspace = context.Get<LabWorkspace>();
                var path = workspace.Resolve(context.Arguments.Text("path")!);
                if (Directory.Exists(path)) throw new InvalidOperationException("That is a folder. Give a file name.");
                return Task.FromResult(new LabAction($"{(File.Exists(path) ? "Replace" : "Create")} {workspace.Relative(path)}", async (running, ct) =>
                {
                    running.Undo.BeforeChange(path);
                    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                    await File.WriteAllTextAsync(workspace.Resolve(path), running.Arguments.Text("content"), new UTF8Encoding(false), ct);
                    return new LabToolResult($"Wrote {workspace.Relative(path)}.");
                }));
            }),

        new("file_delete", "Delete a file", "Deletes a file in the lab's folder. Can be undone.", [FilePath], AimranPermission.ImportDataset, ToolRisk.Ask,
            (context, _) =>
            {
                var (workspace, path) = Existing(context);
                return Task.FromResult(new LabAction($"Delete the file {workspace.Relative(path)}", (running, _) =>
                {
                    running.Undo.BeforeChange(path);
                    File.Delete(workspace.Resolve(path));
                    return Task.FromResult(new LabToolResult($"Deleted {workspace.Relative(path)}."));
                }));
            })
    ];

    private static (LabWorkspace Workspace, string Path) Existing(LabToolContext context)
    {
        var workspace = context.Get<LabWorkspace>();
        var path = workspace.Resolve(context.Arguments.Text("path")!);
        return File.Exists(path) ? (workspace, path) : throw new InvalidOperationException($"There is no file {workspace.Relative(path)}. Use file_list to see the files.");
    }

    /// <summary>The files AI may know about. Links are skipped, because they can lead out of the folder.</summary>
    private static IEnumerable<FileInfo> Files(LabWorkspace workspace, string? folder)
    {
        var start = new DirectoryInfo(string.IsNullOrWhiteSpace(folder) ? workspace.Root : workspace.Resolve(folder));
        if (!start.Exists) throw new InvalidOperationException($"There is no folder {folder}.");
        var waiting = new Stack<DirectoryInfo>([start]);
        while (waiting.TryPop(out var current))
        {
            FileSystemInfo[] entries;
            try { entries = [.. current.EnumerateFileSystemInfos().OrderBy(e => e.Name, StringComparer.OrdinalIgnoreCase)]; }
            catch (UnauthorizedAccessException) { continue; }
            foreach (var entry in entries)
            {
                if (entry.LinkTarget is not null || LabWorkspace.IsProtected(entry.Name)) continue;
                if (entry is DirectoryInfo inner) waiting.Push(inner);
                else if (entry is FileInfo file) yield return file;
            }
        }
    }

    private static async Task<string> TextAsync(LabWorkspace workspace, string path, CancellationToken ct)
    {
        if (new FileInfo(path).Length > LargestText) throw new InvalidOperationException($"{workspace.Relative(path)} is larger than 5 MB. Read data with dataset_preview.");
        var bytes = await File.ReadAllBytesAsync(path, ct);
        if (bytes.Contains((byte)0)) throw new InvalidOperationException($"{workspace.Relative(path)} isn't a text file.");
        return new UTF8Encoding(false).GetString(bytes);
    }
}
