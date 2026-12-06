namespace Unilens;

/// <summary>Path helpers shared by the project model, the workspace and the tools.</summary>
public static class PathUtilities
{
    /// <summary>Whether the file system is treated as case-insensitive (macOS and Windows defaults).</summary>
    public static bool IsCaseInsensitive { get; } = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS();

    /// <summary>The comparison for file paths on this platform.</summary>
    public static StringComparison Comparison { get; } =
        IsCaseInsensitive ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    /// <summary>A full path with platform separators and no trailing separator.</summary>
    public static string Normalize(string path)
    {
        string full = Path.GetFullPath(path);
        string root = Path.GetPathRoot(full) ?? string.Empty;
        return full.Length > root.Length ? full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) : full;
    }

    /// <summary>Whether <paramref name="path"/> is <paramref name="directory"/> or lies below it.</summary>
    public static bool IsUnder(string path, string directory)
    {
        if (!path.StartsWith(directory, Comparison))
        {
            return false;
        }

        return path.Length == directory.Length
            || path[directory.Length] == Path.DirectorySeparatorChar
            || path[directory.Length] == Path.AltDirectorySeparatorChar
            || directory.EndsWith(Path.DirectorySeparatorChar);
    }

    /// <summary>Replaces backslashes with forward slashes.</summary>
    public static string ToForwardSlashes(string path) => path.Replace('\\', '/');

    /// <summary>
    /// Returns <paramref name="path"/> with the case of the names on disk, for case-insensitive file systems. Parts that
    /// do not exist keep their case.
    /// </summary>
    public static string GetRealCase(string path)
    {
        string full = Normalize(path);
        if (!IsCaseInsensitive)
        {
            return full;
        }

        string root = Path.GetPathRoot(full) ?? string.Empty;
        string current = root;
        string[] segments = full[root.Length..].Split(
            [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
            StringSplitOptions.RemoveEmptyEntries);
        foreach (string segment in segments)
        {
            string? actual = null;
            try
            {
                if (Directory.Exists(current))
                {
                    foreach (string entry in Directory.EnumerateFileSystemEntries(current))
                    {
                        string name = Path.GetFileName(entry);
                        if (string.Equals(name, segment, StringComparison.Ordinal))
                        {
                            actual = name;
                            break;
                        }

                        if (actual is null && string.Equals(name, segment, StringComparison.OrdinalIgnoreCase))
                        {
                            actual = name;
                        }
                    }
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                actual = null;
            }

            current = Path.Combine(current, actual ?? segment);
        }

        return current;
    }

    /// <summary>
    /// Returns the full path of <paramref name="path"/> with every symbolic link along it resolved (as <c>realpath</c>
    /// does), so two spellings of one folder (<c>/tmp</c> and <c>/private/tmp</c>) become the same path. Parts that do
    /// not exist, or cannot be read, are kept as they are.
    /// </summary>
    public static string ResolveLinks(string path) => ResolveLinks(Normalize(path), depth: 0);

    private static string ResolveLinks(string full, int depth)
    {
        // A cycle of links stops here; the path is then kept as far as it was resolved.
        const int MaxDepth = 32;
        string root = Path.GetPathRoot(full) ?? string.Empty;
        string[] segments = full[root.Length..].Split(
            [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
            StringSplitOptions.RemoveEmptyEntries);
        string current = root;
        foreach (string segment in segments)
        {
            current = Path.Combine(current, segment);
            FileSystemInfo? target;
            try
            {
                target = new FileInfo(current).ResolveLinkTarget(returnFinalTarget: true);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                target = null;
            }

            if (target is not null && depth < MaxDepth)
            {
                // The target may itself lie under links (a link to /tmp/x on macOS).
                current = ResolveLinks(Normalize(target.FullName), depth + 1);
            }
        }

        return current;
    }
}

/// <summary>An equality comparer for file paths that follows <see cref="PathUtilities.Comparison"/>.</summary>
public sealed class PathComparer : IEqualityComparer<string>, IComparer<string>
{
    /// <summary>The shared instance.</summary>
    public static PathComparer Instance { get; } = new();

    private PathComparer()
    {
    }

    public bool Equals(string? x, string? y) => string.Equals(x, y, PathUtilities.Comparison);

    public int GetHashCode(string obj) =>
        PathUtilities.IsCaseInsensitive ? StringComparer.OrdinalIgnoreCase.GetHashCode(obj) : StringComparer.Ordinal.GetHashCode(obj);

    public int Compare(string? x, string? y) => string.Compare(x, y, PathUtilities.Comparison);
}
