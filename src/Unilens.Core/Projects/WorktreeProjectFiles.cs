using System.Collections.Immutable;
using System.Text.Json;

namespace Unilens.Projects;

/// <summary>The same Unity project in another working tree of the repository.</summary>
/// <param name="UnityRoot">The Unity project root in that working tree.</param>
/// <param name="WorkingTreeTop">The top folder of that working tree.</param>
/// <param name="IsMain">Whether that working tree is the main checkout.</param>
public sealed record WorkingTreeProject(string UnityRoot, string WorkingTreeTop, bool IsMain)
{
    /// <summary>Whether Unity has written project files there.</summary>
    public bool HasProjectFiles => UnityProjectLoader.HasProjectFiles(UnityRoot);
}

/// <summary>
/// For a Unity project in a linked git worktree, which repositories ignore the generated <c>.sln</c> and <c>.csproj</c>
/// files of: the same project in the repository's other working trees, whose project files it can borrow. See
/// docs/unity.md, "Git worktrees".
/// </summary>
/// <param name="UnityRoot">The Unity project root in the worktree.</param>
/// <param name="WorktreeTop">The top folder of the worktree (the Unity root or a folder above it).</param>
/// <param name="Others">The project in the other working trees that have it, best donor first (see <see cref="Find"/>).</param>
public sealed record WorktreeProjectFiles(string UnityRoot, string WorktreeTop, ImmutableArray<WorkingTreeProject> Others)
{
    /// <summary>
    /// The layout for <paramref name="unityRoot"/> when it lies in a linked worktree, else <c>null</c> (a main checkout,
    /// a plain clone, a submodule, or no repository). The other working trees that hold the project
    /// (<c>Assets/</c> and <c>ProjectSettings/ProjectVersion.txt</c> at the same place) are ordered as donors: those with
    /// the same Unity version first, then the main checkout, then the most recently generated project files.
    /// </summary>
    public static WorktreeProjectFiles? Find(string unityRoot)
    {
        string root = PathUtilities.Normalize(unityRoot);
        if (GitWorktrees.FindCheckout(root) is not { IsLinkedWorktree: true } checkout)
        {
            return null;
        }

        string relative = Path.GetRelativePath(checkout.Top, root);
        string? version = ReadEditorVersion(root);
        List<(WorkingTreeProject Project, bool SameVersion, DateTime Generated)> others = [];
        foreach (GitWorkingTree tree in GitWorktrees.FindOtherWorkingTrees(checkout))
        {
            string other = PathUtilities.Normalize(Path.Combine(tree.Top, relative));
            if (!Directory.Exists(Path.Combine(other, "Assets")) || ReadEditorVersion(other) is not { } otherVersion)
            {
                continue;
            }

            others.Add((
                new WorkingTreeProject(other, tree.Top, tree.IsMain),
                string.Equals(otherVersion, version, StringComparison.Ordinal),
                GetGeneratedTime(other)));
        }

        return new WorktreeProjectFiles(
            root,
            checkout.Top,
            [.. others
                .OrderByDescending(o => o.SameVersion)
                .ThenByDescending(o => o.Project.IsMain)
                .ThenByDescending(o => o.Generated)
                .Select(o => o.Project)]);
    }

    /// <summary>The project of another working tree to borrow project files from: the first that has them.</summary>
    public WorkingTreeProject? FindDonor() => Others.FirstOrDefault(o => o.HasProjectFiles);

    private static string? ReadEditorVersion(string unityRoot)
    {
        string path = Path.Combine(unityRoot, "ProjectSettings", "ProjectVersion.txt");
        try
        {
            if (!File.Exists(path))
            {
                return null;
            }

            foreach (string line in File.ReadLines(path))
            {
                if (line.StartsWith("m_EditorVersion:", StringComparison.Ordinal))
                {
                    return line["m_EditorVersion:".Length..].Trim();
                }
            }

            return string.Empty;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static DateTime GetGeneratedTime(string unityRoot)
    {
        try
        {
            return Directory.EnumerateFiles(unityRoot, "*.sln")
                .Concat(Directory.EnumerateFiles(unityRoot, "*.csproj"))
                .Select(File.GetLastWriteTimeUtc)
                .DefaultIfEmpty(DateTime.MinValue)
                .Max();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return DateTime.MinValue;
        }
    }
}

/// <summary>
/// Maps the paths of project files borrowed from another working tree to the worktree: a path under the donor's
/// <c>Library/</c> to the worktree's own <c>Library/</c> file when that exists, else the donor's; any other path under
/// the donor's working tree to the same place in the worktree; anything else (the Unity editor, a package outside the
/// repository) stays. Both the given and the link-resolved spelling of a donor folder are recognized, since Unity
/// writes the path it opened.
/// </summary>
internal sealed class BorrowedFileMapping
{
    private readonly string _library;
    private readonly string _worktreeTop;
    private readonly string _donorLibrary;
    private readonly string _donorTop;
    private readonly string[] _donorLibrarySpellings;
    private readonly string[] _donorTopSpellings;

    public BorrowedFileMapping(string unityRoot, string worktreeTop, WorkingTreeProject donor)
    {
        Donor = donor;
        _library = Path.Combine(unityRoot, "Library");
        _worktreeTop = worktreeTop;
        _donorLibrary = Path.Combine(donor.UnityRoot, "Library");
        _donorTop = donor.WorkingTreeTop;
        _donorLibrarySpellings = Spellings(_donorLibrary);
        _donorTopSpellings = Spellings(_donorTop);
        LockedPackages = ReadLockedPackages(unityRoot);
        DonorLockedPackages = ReadLockedPackages(donor.UnityRoot);
    }

    /// <summary>The project whose files are borrowed.</summary>
    public WorkingTreeProject Donor { get; }

    /// <summary>
    /// The packages of the worktree's <c>Packages/packages-lock.json</c>, each with what pins it (its version and, for a
    /// git package, the commit hash); <c>null</c> when the worktree has no readable lock file.
    /// </summary>
    public IReadOnlyDictionary<string, string>? LockedPackages { get; }

    /// <summary>The same for the donor's lock file: its package folders hold the versions it pins.</summary>
    public IReadOnlyDictionary<string, string>? DonorLockedPackages { get; }

    /// <summary>The donor's <c>Library/</c> and the worktree's, where package files and compiled assemblies are.</summary>
    public IEnumerable<string> LibraryFolders => [_library, _donorLibrary];

    /// <summary>The project file with every item mapped to the worktree.</summary>
    public CsprojFile Map(CsprojFile file) => file with
    {
        // A file the worktree lacks is not compiled, even when the donor has it.
        Compile = [.. file.Compile.Select(p => Map(p, fallBackToDonor: false)).Distinct(PathComparer.Instance)],
        // Assemblies and analyzers the worktree lacks (a sparse checkout, a file the branch removed) come from the donor.
        References = [.. file.References.Select(p => Map(p, fallBackToDonor: true)).Distinct(PathComparer.Instance)],
        Analyzers = [.. file.Analyzers.Select(p => Map(p, fallBackToDonor: true)).Distinct(PathComparer.Instance)],
        AdditionalFiles = [.. file.AdditionalFiles.Select(p => Map(p, fallBackToDonor: false)).Distinct(PathComparer.Instance)],
    };

    /// <summary>The compiled assembly of a package: the worktree's own when it exists, else the donor's, else <c>null</c>.</summary>
    public string? FindScriptAssembly(string assemblyName)
    {
        foreach (string library in LibraryFolders)
        {
            string path = Path.Combine(library, "ScriptAssemblies", assemblyName + ".dll");
            if (File.Exists(path))
            {
                return path;
            }
        }

        return null;
    }

    /// <summary>
    /// Whether <paramref name="path"/> is a file of a cached package that the worktree's lock file does not have (never,
    /// when the worktree has no lock file).
    /// </summary>
    public bool IsInPackageNotLocked(string path) =>
        LockedPackages is not null && GetPackageName(path) is { } package && !LockedPackages.ContainsKey(package);

    /// <summary>The cached packages of <paramref name="paths"/> that the two lock files pin differently.</summary>
    public IEnumerable<string> FindPackagesPinnedDifferently(IEnumerable<string> paths)
    {
        if (LockedPackages is null || DonorLockedPackages is null)
        {
            return [];
        }

        return paths
            .Select(GetPackageName)
            .OfType<string>()
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(package => LockedPackages.TryGetValue(package, out string? pin)
                && DonorLockedPackages.TryGetValue(package, out string? donorPin)
                && !string.Equals(pin, donorPin, StringComparison.Ordinal));
    }

    /// <summary>
    /// The package name of a path under <c>Library/PackageCache/&lt;name&gt;@&lt;version&gt;/</c> of the worktree or the
    /// donor; <c>null</c> elsewhere.
    /// </summary>
    private string? GetPackageName(string path)
    {
        foreach (string library in LibraryFolders)
        {
            string cache = Path.Combine(library, "PackageCache");
            if (!PathUtilities.IsUnder(path, cache) || path.Length <= cache.Length + 1)
            {
                continue;
            }

            string folder = path[(cache.Length + 1)..].Split(['/', '\\'], 2)[0];
            int at = folder.IndexOf('@', StringComparison.Ordinal);
            return at > 0 ? folder[..at] : folder;
        }

        return null;
    }

    internal string Map(string path, bool fallBackToDonor)
    {
        if (TryRebase(path, _donorLibrarySpellings, out string? libraryRest))
        {
            string own = Join(_library, libraryRest);
            return File.Exists(own) || Directory.Exists(own) ? own : Join(_donorLibrary, libraryRest);
        }

        if (TryRebase(path, _donorTopSpellings, out string? rest))
        {
            string mapped = Join(_worktreeTop, rest);
            if (fallBackToDonor && !File.Exists(mapped))
            {
                string donorPath = Join(_donorTop, rest);
                if (File.Exists(donorPath))
                {
                    return donorPath;
                }
            }

            return mapped;
        }

        return path;
    }

    private static bool TryRebase(string path, string[] prefixes, out string rest)
    {
        foreach (string prefix in prefixes)
        {
            if (PathUtilities.IsUnder(path, prefix))
            {
                rest = path[prefix.Length..].TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                return true;
            }
        }

        rest = string.Empty;
        return false;
    }

    private static string Join(string folder, string rest) => rest.Length == 0 ? folder : PathUtilities.Normalize(Path.Combine(folder, rest));

    private static string GetString(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? string.Empty
            : string.Empty;

    private static string[] Spellings(string folder)
    {
        string resolved = PathUtilities.ResolveLinks(folder);
        return PathComparer.Instance.Equals(resolved, folder) ? [folder] : [folder, resolved];
    }

    private static Dictionary<string, string>? ReadLockedPackages(string unityRoot)
    {
        string path = Path.Combine(unityRoot, "Packages", "packages-lock.json");
        try
        {
            if (!File.Exists(path))
            {
                return null;
            }

            using FileStream stream = new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using JsonDocument document = JsonDocument.Parse(stream);
            if (!document.RootElement.TryGetProperty("dependencies", out JsonElement dependencies) || dependencies.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            Dictionary<string, string> packages = new(StringComparer.OrdinalIgnoreCase);
            foreach (JsonProperty package in dependencies.EnumerateObject())
            {
                // A git package's folder name is not its commit (a ?path= package gets another hash), so the pins of the
                // two lock files are compared, never a folder name with a pin.
                packages[package.Name] = GetString(package.Value, "version") + "#" + GetString(package.Value, "hash");
            }

            return packages;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }
}
