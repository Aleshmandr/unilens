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
    public static string Normalize(string path) => TrimEndingSeparators(Path.GetFullPath(path));

    private static string TrimEndingSeparators(string full)
    {
        string root = Path.GetPathRoot(full) ?? string.Empty;
        return full.Length > root.Length ? full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) : full;
    }

    /// <summary>
    /// The full path of a path that a client or another program gave: a tool argument, <c>--project</c>, a path in a file
    /// git wrote. A relative path is taken from <paramref name="baseFolder"/>. On Windows a path is absolute only when it
    /// is fully qualified (<c>\Users</c> lies on <paramref name="baseFolder"/>'s drive, not the current one), the
    /// spellings of Git Bash and WSL (<c>/c/Users/…</c>, <c>/mnt/c/Users/…</c>) name the drive's path
    /// (<see cref="FromPosixDrivePath"/>), and a <c>\\?\</c> prefix is dropped, so the path compares equal to the
    /// project's paths and its 8.3 short names are expanded.
    /// </summary>
    public static string ToFullPath(string path, string baseFolder)
    {
        if (!OperatingSystem.IsWindows())
        {
            return Normalize(Path.IsPathRooted(path) ? path : Path.Combine(baseFolder, path));
        }

        return TrimEndingSeparators(Path.GetFullPath(StripExtendedPrefix(FromPosixDrivePath(path)), baseFolder));
    }

    /// <summary>
    /// On Windows, the Windows path of a drive path as Git Bash (<c>/c/Users/x</c>), WSL (<c>/mnt/c/Users/x</c>) or
    /// Cygwin (<c>/cygdrive/c/Users/x</c>) spells it: <c>C:\Users\x</c>. An agent working in Git Bash passes such paths,
    /// which Windows would otherwise read as <c>\c\Users\x</c> on the current drive. Any other path, and every path on
    /// other systems, is returned as it is.
    /// </summary>
    public static string FromPosixDrivePath(string path)
    {
        if (!OperatingSystem.IsWindows() || path.Length < 2 || path[0] != '/')
        {
            return path;
        }

        // The slash before the drive letter: /c/…, /mnt/c/… or /cygdrive/c/….
        int slash = path.StartsWith("/mnt/", StringComparison.Ordinal) ? "/mnt".Length
            : path.StartsWith("/cygdrive/", StringComparison.Ordinal) ? "/cygdrive".Length
            : 0;
        int letter = slash + 1;
        int rest = letter + 1;
        if (path.Length < rest || !char.IsAsciiLetter(path[letter]) || (path.Length > rest && path[rest] != '/' && path[rest] != '\\'))
        {
            return path;
        }

        return $"{char.ToUpperInvariant(path[letter])}:\\{path[rest..].TrimStart('/', '\\').Replace('/', '\\')}";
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
    /// do not exist keep their case. On Windows it is the one spelling of a path: the drive letter in upper case, a UNC
    /// root (<c>\\server\share</c>) in lower case, long names instead of 8.3 short names (<c>C:\Users\ALEXAN~1</c>) and no
    /// <c>\\?\</c> prefix, so every spelling of one project folder gets one daemon. Links are not resolved here (see
    /// <see cref="ResolveLinks(string)"/>), and neither are substituted or mapped network drives, whose paths agents pass
    /// as they are.
    /// </summary>
    public static string GetRealCase(string path)
    {
        string full = Normalize(path);
        if (OperatingSystem.IsWindows())
        {
            // Path.GetFullPath expands 8.3 short names (as far as the path exists) but leaves a \\?\ path untouched, so
            // the prefix goes first and the path is normalized again.
            full = WithCanonicalRoot(Normalize(StripExtendedPrefix(full)));
        }

        return IsCaseInsensitive ? FindCaseOnDisk(full) : full;
    }

    private static string FindCaseOnDisk(string full)
    {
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

    /// <summary><c>\\?\C:\x</c> as <c>C:\x</c> and <c>\\?\UNC\server\share\x</c> as <c>\\server\share\x</c>.</summary>
    private static string StripExtendedPrefix(string path)
    {
        const string Extended = @"\\?\";
        const string ExtendedUnc = @"\\?\UNC\";
        if (path.StartsWith(ExtendedUnc, StringComparison.OrdinalIgnoreCase))
        {
            return @"\\" + path[ExtendedUnc.Length..];
        }

        return path.StartsWith(Extended, StringComparison.Ordinal) && path.Length > Extended.Length + 1
            && char.IsAsciiLetter(path[Extended.Length]) && path[Extended.Length + 1] == ':'
            ? path[Extended.Length..]
            : path;
    }

    /// <summary>
    /// The root of a full Windows path in one case, since Windows ignores the case of drive letters, servers and shares:
    /// <c>c:\x</c> as <c>C:\x</c> and <c>\\Server\Share\x</c> as <c>\\server\share\x</c>. The names of shares cannot be
    /// read back from the server as the names in a folder can, so their case is chosen rather than found.
    /// </summary>
    private static string WithCanonicalRoot(string full)
    {
        if (full.Length >= 2 && full[1] == ':' && char.IsAsciiLetterLower(full[0]))
        {
            return char.ToUpperInvariant(full[0]) + full[1..];
        }

        // Device paths (\\?\Volume{…}\, \\.\pipe\) are not UNC paths and are kept as they are.
        bool isUnc = full.StartsWith(@"\\", StringComparison.Ordinal)
            && !full.StartsWith(@"\\?\", StringComparison.Ordinal)
            && !full.StartsWith(@"\\.\", StringComparison.Ordinal);
        return isUnc && Path.GetPathRoot(full) is { Length: > 2 } root
            ? root.ToLowerInvariant() + full[root.Length..]
            : full;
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
