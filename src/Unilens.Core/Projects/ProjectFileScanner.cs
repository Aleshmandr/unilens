using System.Collections.Immutable;

namespace Unilens.Projects;

/// <summary>The files of interest found by one walk over <c>Assets/</c> and <c>Packages/</c>.</summary>
internal sealed record ProjectFileScan(
    ImmutableArray<string> SourceFiles,
    ImmutableArray<string> AssemblyDefinitions,
    ImmutableArray<string> EditorConfigFiles);

/// <summary>Walks the folders Unity imports, skipping what Unity ignores (hidden names, names ending in <c>~</c>).</summary>
internal static class ProjectFileScanner
{
    /// <summary>The folders under the project root that Unity imports scripts from.</summary>
    public static readonly string[] ScannedFolders = ["Assets", "Packages"];

    public static ProjectFileScan Scan(string rootPath)
    {
        List<string> sources = [];
        List<string> definitions = [];
        List<string> editorConfigs = [];
        foreach (string folder in ScannedFolders)
        {
            string path = Path.Combine(rootPath, folder);
            if (Directory.Exists(path))
            {
                Walk(path, sources, definitions, editorConfigs);
            }
        }

        sources.Sort(PathComparer.Instance);
        definitions.Sort(PathComparer.Instance);
        editorConfigs.Sort(PathComparer.Instance);
        return new ProjectFileScan([.. sources], [.. definitions], [.. editorConfigs]);
    }

    /// <summary>
    /// Walks one folder with the same ignore rules: its <c>.cs</c> files, assembly definitions and <c>.editorconfig</c>
    /// files (a moved or copied folder may bring an <c>.asmdef</c> along).
    /// </summary>
    public static ProjectFileScan ScanFolder(string folder)
    {
        List<string> sources = [];
        List<string> definitions = [];
        List<string> editorConfigs = [];
        if (Directory.Exists(folder))
        {
            Walk(folder, sources, definitions, editorConfigs);
        }

        return new ProjectFileScan([.. sources], [.. definitions], [.. editorConfigs]);
    }

    /// <summary>Whether Unity ignores a file or folder name: hidden names and names ending with <c>~</c>.</summary>
    public static bool IsIgnoredName(string name) =>
        name.Length == 0 || name[0] == '.' || name[^1] == '~' || string.Equals(name, "cvs", StringComparison.OrdinalIgnoreCase);

    private static void Walk(string folder, List<string> sources, List<string> definitions, List<string> editorConfigs)
    {
        Stack<string> pending = new();
        pending.Push(folder);
        while (pending.Count > 0)
        {
            string current = pending.Pop();
            try
            {
                foreach (FileSystemInfo entry in new DirectoryInfo(current).EnumerateFileSystemInfos())
                {
                    string name = entry.Name;
                    if (string.Equals(name, ".editorconfig", StringComparison.OrdinalIgnoreCase))
                    {
                        editorConfigs.Add(entry.FullName);
                        continue;
                    }

                    if (IsIgnoredName(name))
                    {
                        continue;
                    }

                    if (entry is DirectoryInfo)
                    {
                        pending.Push(entry.FullName);
                    }
                    else if (name.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
                    {
                        sources.Add(entry.FullName);
                    }
                    else if (name.EndsWith(".asmdef", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".asmref", StringComparison.OrdinalIgnoreCase))
                    {
                        definitions.Add(entry.FullName);
                    }
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // A folder that vanishes or cannot be read during the walk is skipped; the watcher catches up later.
            }
        }
    }
}
