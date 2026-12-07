using System.Diagnostics;

namespace Unilens.Projects;

/// <summary>Finds the root folder of the Unity project that contains a path, or the one below a folder.</summary>
public static class ProjectRootLocator
{
    /// <summary>
    /// Folders never searched for a project below a starting folder: build output, caches and package stores, which can
    /// be large and never hold a Unity project of their own. Compared without case.
    /// </summary>
    private static readonly HashSet<string> SkippedFolders = new(StringComparer.OrdinalIgnoreCase)
    {
        "Assets", "Library", "Temp", "Logs", "obj", "bin", "Build", "Builds", "node_modules", "Packages", "PackageCache",
        "DerivedData", "Pods",
    };

    private static readonly EnumerationOptions FolderEnumeration = new()
    {
        RecurseSubdirectories = false,
        IgnoreInaccessible = true,
        ReturnSpecialDirectories = false,
        // Symbolic links are never followed: a link can point anywhere, or back up the tree.
        AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.Hidden | FileAttributes.System,
    };

    /// <summary>
    /// Walks up from <paramref name="startPath"/> to the first folder that has both <c>Assets/</c> and
    /// <c>ProjectSettings/ProjectVersion.txt</c>. Returns <c>null</c> outside a Unity project, and for a path the project
    /// does not own: one in a folder Unity ignores (a name starting with <c>.</c> or ending in <c>~</c>, such as
    /// <c>.claude/worktrees/</c>), or one in a linked git worktree of the project's own repository nested in it that is
    /// not a Unity project itself (a sparse checkout), whose files belong to another checkout. A linked worktree of
    /// another repository (an embedded package checked out with <c>git worktree add</c>) is part of the project.
    /// </summary>
    public static string? Find(string startPath)
    {
        string start = PathUtilities.Normalize(startPath);
        string? directory = Directory.Exists(start) ? start : Path.GetDirectoryName(start);
        // The repositories of the linked worktrees whose tops the walk went through.
        List<string> crossedRepositories = [];
        while (directory is not null)
        {
            if (IsProjectRoot(directory))
            {
                return IsIgnoredBelow(directory, start) || IsInOtherCheckoutOf(directory, crossedRepositories) ? null : Path.GetFullPath(directory);
            }

            if (GitWorktrees.FindLinkedWorktreeAt(directory) is { } worktree)
            {
                crossedRepositories.Add(worktree.CommonDirectory);
            }

            directory = Path.GetDirectoryName(directory);
        }

        return null;
    }

    /// <summary>
    /// Whether the walk up to <paramref name="root"/> went through the top of a linked worktree of the repository that
    /// holds the root: the path then lies in another checkout of that repository nested in the project.
    /// </summary>
    private static bool IsInOtherCheckoutOf(string root, List<string> crossedRepositories) =>
        crossedRepositories.Count > 0
        && GitWorktrees.FindCheckout(root) is { } checkout
        && crossedRepositories.Contains(checkout.CommonDirectory, PathComparer.Instance);

    /// <summary>Whether a path below a project root goes through a file or folder name that Unity ignores.</summary>
    private static bool IsIgnoredBelow(string root, string path) =>
        path.Length > root.Length
        && Path.GetRelativePath(root, path)
            .Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries)
            .Any(ProjectFileScanner.IsIgnoredName);

    /// <summary>
    /// The Unity project to serve for a session started in <paramref name="startFolder"/>: the project that contains it
    /// (<see cref="Find"/>), or else the only project in its subfolders down to <see cref="ProjectSearchLimits.MaxDepth"/>
    /// levels (a repository with the Unity project in a subfolder). Hidden folders, symbolic links, build output and
    /// caches are not searched, and neither is anything below a home folder, a folder above it or the root of a file
    /// system: they are never the folder of one project, and a home folder holds folders the system protects.
    /// </summary>
    public static ProjectDiscovery Discover(string startFolder, ProjectSearchLimits? limits = null)
    {
        string start = Path.TrimEndingDirectorySeparator(Path.GetFullPath(startFolder));
        if (Find(start) is { } root)
        {
            return new ProjectDiscovery(start, root, [], SearchedBelow: false, SearchCut: false);
        }

        if (!Directory.Exists(start) || IsHomeOrAbove(start))
        {
            return new ProjectDiscovery(start, null, [], SearchedBelow: false, SearchCut: false);
        }

        (List<string> projects, bool cut) = FindBelow(start, limits ?? ProjectSearchLimits.Default);
        string? only = projects.Count == 1 && !cut ? projects[0] : null;
        return new ProjectDiscovery(start, only, projects, SearchedBelow: true, SearchCut: cut);
    }

    private static bool IsProjectRoot(string directory) =>
        Directory.Exists(Path.Combine(directory, "Assets"))
        && File.Exists(Path.Combine(directory, "ProjectSettings", "ProjectVersion.txt"));

    /// <summary>Breadth first, so a search that stops at its limits has looked at the nearest folders.</summary>
    private static (List<string> Projects, bool Cut) FindBelow(string start, ProjectSearchLimits limits)
    {
        List<string> projects = [];
        Queue<(string Path, int Depth)> pending = new();
        pending.Enqueue((start, 0));
        long started = Stopwatch.GetTimestamp();
        int examined = 0;
        bool cut = false;
        while (!cut && pending.TryDequeue(out (string Path, int Depth) folder))
        {
            try
            {
                foreach (string child in Directory.EnumerateDirectories(folder.Path, "*", FolderEnumeration))
                {
                    if (++examined > limits.MaxFolders || Stopwatch.GetElapsedTime(started) > limits.TimeBudget)
                    {
                        cut = true;
                        break;
                    }

                    string name = Path.GetFileName(child);
                    if (name.StartsWith('.') || name.EndsWith('~') || SkippedFolders.Contains(name))
                    {
                        continue;
                    }

                    if (IsProjectRoot(child))
                    {
                        // A project's own subfolders are its code and assets, not other projects.
                        projects.Add(Path.GetFullPath(child));
                    }
                    else if (folder.Depth + 1 < limits.MaxDepth)
                    {
                        pending.Enqueue((child, folder.Depth + 1));
                    }
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // A folder removed or closed to us while it is read holds no project we could serve.
            }
        }

        projects.Sort(StringComparer.Ordinal);
        return (projects, cut);
    }

    private static bool IsHomeOrAbove(string folder) =>
        IsHomeOrAbove(folder, Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));

    /// <summary>
    /// Whether <paramref name="folder"/> (a full path) is the root of a file system, the home folder or a folder above it.
    /// On Windows in any case: <c>c:\users\x</c> is the home folder <c>C:\Users\x</c>.
    /// </summary>
    internal static bool IsHomeOrAbove(string folder, string home)
    {
        // Windows only: agents there spell the drive and the user folder in either case. macOS ignores case too, but
        // this guard keeps the exact comparison it has always made there.
        StringComparison comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (Path.GetPathRoot(folder) is { Length: > 0 } fileSystemRoot
            && string.Equals(Path.TrimEndingDirectorySeparator(fileSystemRoot), folder, comparison))
        {
            return true;
        }

        if (home.Length == 0)
        {
            return false;
        }

        home = Path.TrimEndingDirectorySeparator(Path.GetFullPath(home));
        return string.Equals(home, folder, comparison)
            || home.StartsWith(folder + Path.DirectorySeparatorChar, comparison);
    }
}
