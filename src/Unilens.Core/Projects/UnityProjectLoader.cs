using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Collections.Immutable;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Unilens.Workspace;

namespace Unilens.Projects;

/// <summary>
/// Reads a Unity project from the solution and the legacy-format project files Unity writes into the project root, or,
/// for a linked git worktree without them, those of another working tree of the repository mapped to the worktree.
/// See docs/unity.md for the rules.
/// </summary>
public sealed class UnityProjectLoader : IProjectModelLoader
{
    private const string TestableSuffix = "-testable";

    private readonly ILogger _logger;

    public UnityProjectLoader(ILogger<UnityProjectLoader>? logger = null)
    {
        _logger = logger ?? NullLogger<UnityProjectLoader>.Instance;
    }

    /// <summary>The names of Unity's predefined assemblies, which are always source projects.</summary>
    public static readonly ImmutableHashSet<string> PredefinedAssemblies = ImmutableHashSet.Create(
        StringComparer.OrdinalIgnoreCase,
        UnityAssemblyRules.AssemblyCSharp,
        UnityAssemblyRules.AssemblyCSharpFirstpass,
        UnityAssemblyRules.AssemblyCSharpEditor,
        UnityAssemblyRules.AssemblyCSharpEditorFirstpass);

    public ProjectModel Load(string rootPath, UnilensConfiguration configuration, CancellationToken cancellationToken = default)
    {
        string root = PathUtilities.Normalize(rootPath);
        // Each model file is stamped before it is read, so a write that lands during the load is seen later.
        ConcurrentDictionary<string, FileStamp> stamps = new(PathComparer.Instance);
        void Stamp(string path)
        {
            if (FileStamp.TryGet(path) is { } stamp)
            {
                stamps[path] = stamp;
            }
        }

        // Repositories ignore the files Unity generates, so a linked worktree has none until Unity opens it: it borrows
        // those of another working tree, with every path mapped to the worktree.
        WorktreeProjectFiles? worktree = HasProjectFiles(root) ? null : WorktreeProjectFiles.Find(root);
        WorkingTreeProject? donor = worktree?.FindDonor();
        BorrowedFileMapping? mapping = donor is null ? null : new BorrowedFileMapping(root, worktree!.WorktreeTop, donor);
        string projectFilesRoot = donor?.UnityRoot ?? root;

        string? solutionPath = FindSolution(projectFilesRoot);
        if (solutionPath is not null)
        {
            Stamp(solutionPath);
        }

        ImmutableArray<string> csprojPaths = solutionPath is not null
            ? SolutionReader.ReadProjectPaths(solutionPath)
            : [.. Directory.EnumerateFiles(projectFilesRoot, "*.csproj").Order(PathComparer.Instance)];

        List<SkippedProject> skipped = [];
        CsprojFile?[] files = new CsprojFile?[csprojPaths.Length];
        string?[] errors = new string?[csprojPaths.Length];
        Parallel.For(0, csprojPaths.Length, new ParallelOptions { CancellationToken = cancellationToken }, index =>
        {
            Stamp(csprojPaths[index]);
            CsprojFile? file = File.Exists(csprojPaths[index]) ? CsprojReader.TryRead(csprojPaths[index], out errors[index]) : null;
            files[index] = file is not null && mapping is not null ? mapping.Map(file) : file;
        });

        List<CsprojFile> readFiles = [];
        for (int index = 0; index < csprojPaths.Length; index++)
        {
            string name = Path.GetFileNameWithoutExtension(csprojPaths[index]);
            if (files[index] is { } file)
            {
                readFiles.Add(file);
            }
            else if (errors[index] is { } error)
            {
                skipped.Add(new SkippedProject(name, csprojPaths[index], $"cannot read the project file: {error}"));
            }
            else
            {
                skipped.Add(new SkippedProject(name, csprojPaths[index], "listed in the solution, but the project file does not exist"));
            }
        }

        Dictionary<string, string> aliases = new(StringComparer.OrdinalIgnoreCase);
        List<CsprojFile> kept = Deduplicate(readFiles, skipped, aliases);
        if (mapping is not null)
        {
            LeaveOutPackagesNotLocked(kept, skipped, mapping);
        }

        string libraryPath = Path.Combine(root, "Library");
        string[] libraryFolders = mapping is null ? [libraryPath] : [.. mapping.LibraryFolders];
        Dictionary<string, (CsprojFile File, ProjectKind Kind)> candidates = new(StringComparer.OrdinalIgnoreCase);
        List<(string Project, string Package)> packageMismatches = [];
        foreach (CsprojFile file in kept)
        {
            bool predefined = PredefinedAssemblies.Contains(file.AssemblyName);
            if (file.Compile.IsEmpty && !predefined)
            {
                skipped.Add(new SkippedProject(file.Name, file.Path, "has no source files"));
                continue;
            }

            bool isPackage = !predefined && file.Compile.All(path => libraryFolders.Any(library => PathUtilities.IsUnder(path, library)));
            if (mapping is not null)
            {
                packageMismatches.AddRange(mapping.FindPackagesPinnedDifferently(file.Compile).Select(package => (file.Name, package)));
            }

            candidates[file.Name] = (file, isPackage ? ProjectKind.Package : ProjectKind.Source);
        }

        HashSet<string> used = FindUsedProjects(candidates, aliases);
        foreach ((string name, (CsprojFile file, ProjectKind kind)) in candidates)
        {
            if (!used.Contains(name))
            {
                skipped.Add(new SkippedProject(name, file.Path, "package not used by any source project"));
            }
        }

        string scriptAssemblies = Path.Combine(libraryPath, "ScriptAssemblies");
        Dictionary<string, (ProjectLoadMode Mode, string? AssemblyPath)> modes = new(StringComparer.OrdinalIgnoreCase);
        foreach (CsprojFile file in kept.Where(f => used.Contains(f.Name)))
        {
            if (candidates[file.Name].Kind == ProjectKind.Source || configuration.Packages.LoadAsSource)
            {
                modes[file.Name] = (ProjectLoadMode.Sources, null);
                continue;
            }

            string? assemblyPath = mapping is not null
                ? mapping.FindScriptAssembly(file.AssemblyName)
                : Path.Combine(scriptAssemblies, file.AssemblyName + ".dll");
            modes[file.Name] = assemblyPath is not null && File.Exists(assemblyPath) ? (ProjectLoadMode.Assembly, assemblyPath) : (ProjectLoadMode.Sources, null);
        }

        cancellationToken.ThrowIfCancellationRequested();
        ProjectFileScan scan = ProjectFileScanner.Scan(root);
        ImmutableArray<AssemblyDefinitionFile> definitions =
            [.. scan.AssemblyDefinitions.Select(path =>
            {
                Stamp(path);
                return UnityAssemblyRules.ReadDefinition(path);
            }).OfType<AssemblyDefinitionFile>()];
        (Dictionary<string, List<string>> unlisted, List<string> unassigned) = AssignUnlistedFiles(root, scan, definitions, readFiles, kept, used, modes);

        SortedSet<string> missing = new(PathComparer.Instance);
        List<ProjectSpec> projects = [];
        foreach (CsprojFile file in kept.Where(f => used.Contains(f.Name)))
        {
            (ProjectLoadMode mode, string? assemblyPath) = modes[file.Name];
            List<string> metadataReferences = [];
            foreach (string reference in file.References)
            {
                if (File.Exists(reference))
                {
                    metadataReferences.Add(reference);
                }
                else
                {
                    missing.Add(reference);
                }
            }

            List<string> projectReferences = [];
            foreach (string referenceName in file.ProjectReferences)
            {
                string target = aliases.GetValueOrDefault(referenceName, referenceName);
                if (!modes.TryGetValue(target, out (ProjectLoadMode Mode, string? AssemblyPath) targetMode))
                {
                    _logger.LogDebug("{Project}: reference to {Reference}, which is not loaded", file.Name, referenceName);
                    continue;
                }

                string targetName = candidates[target].File.Name;
                if (targetMode.Mode == ProjectLoadMode.Assembly)
                {
                    metadataReferences.Add(targetMode.AssemblyPath!);
                }
                else if (!string.Equals(targetName, file.Name, StringComparison.OrdinalIgnoreCase))
                {
                    projectReferences.Add(targetName);
                }
            }

            List<string> analyzers = [];
            foreach (string analyzer in file.Analyzers)
            {
                if (File.Exists(analyzer))
                {
                    analyzers.Add(analyzer);
                }
                else
                {
                    missing.Add(analyzer);
                }
            }

            ImmutableArray<string> extra = unlisted.TryGetValue(file.Name, out List<string>? extraFiles) ? [.. extraFiles] : [];
            ImmutableArray<string> documents = mode == ProjectLoadMode.Sources
                ? [.. file.Compile.Where(File.Exists).Concat(extra)]
                : file.Compile;

            projects.Add(new ProjectSpec(
                file.Name,
                file.AssemblyName,
                file.Path,
                candidates[file.Name].Kind,
                mode,
                documents,
                extra,
                assemblyPath,
                [.. metadataReferences.Distinct(PathComparer.Instance)],
                [.. projectReferences.Distinct(StringComparer.OrdinalIgnoreCase)],
                [.. analyzers],
                file.AdditionalFiles,
                file.Defines,
                file.LangVersion,
                file.Nullable,
                file.AllowUnsafe,
                file.NoWarn));
        }

        return new ProjectModel(
            root,
            solutionPath,
            [.. projects],
            [.. skipped.OrderBy(s => s.Name, StringComparer.OrdinalIgnoreCase)],
            [.. missing],
            FindEditorConfigFiles(root, scan),
            definitions)
        {
            FileStamps = stamps.ToImmutableDictionary(PathComparer.Instance),
            Borrowed = donor is null
                ? null
                : new BorrowedProjectFiles(
                    donor.UnityRoot,
                    [.. packageMismatches.Where(p => used.Contains(p.Project)).Select(p => p.Package).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.Ordinal)]),
            // While borrowing, only the donor's files matter; while no working tree has any, every working tree's do.
            ProjectFileFolders = donor is not null ? [donor.UnityRoot] : worktree is null ? [] : [.. worktree.Others.Select(o => o.UnityRoot)],
            UnassignedSourceFiles = [.. unassigned.Order(PathComparer.Instance)],
            ListedSourceFiles = IndexListedFiles(readFiles, kept.Where(f => used.Contains(f.Name) && modes[f.Name].Mode == ProjectLoadMode.Sources)),
        };
    }

    /// <summary>Every file the project files list, with the projects loaded from sources that compile it.</summary>
    private static FrozenDictionary<string, ImmutableArray<string>> IndexListedFiles(List<CsprojFile> readFiles, IEnumerable<CsprojFile> loadedFromSources)
    {
        Dictionary<string, List<string>> projects = new(PathComparer.Instance);
        foreach (string path in readFiles.SelectMany(f => f.Compile))
        {
            projects.TryAdd(path, []);
        }

        foreach (CsprojFile file in loadedFromSources)
        {
            foreach (string path in file.Compile)
            {
                if (!projects.TryGetValue(path, out List<string>? names))
                {
                    names = [];
                    projects[path] = names;
                }

                names.Add(file.Name);
            }
        }

        return projects.ToFrozenDictionary(pair => pair.Key, pair => pair.Value.ToImmutableArray(), PathComparer.Instance);
    }

    /// <summary>
    /// Leaves out the files of the packages the worktree's lock file does not have: packages of the donor's branch that
    /// this branch does not use. Their types would clash with this branch's copy of the code, if it has one (a package
    /// moved into <c>Assets/</c>), and an assembly reference file of such a package would add them to an assembly of
    /// <c>Assets/</c>. A project left with no files is skipped.
    /// </summary>
    private static void LeaveOutPackagesNotLocked(List<CsprojFile> files, List<SkippedProject> skipped, BorrowedFileMapping mapping)
    {
        for (int index = files.Count - 1; index >= 0; index--)
        {
            CsprojFile file = files[index];
            ImmutableArray<string> compile = [.. file.Compile.Where(path => !mapping.IsInPackageNotLocked(path))];
            if (compile.Length == file.Compile.Length)
            {
                continue;
            }

            if (compile.IsEmpty)
            {
                skipped.Add(new SkippedProject(file.Name, file.Path, "package not in this worktree's Packages/packages-lock.json"));
                files.RemoveAt(index);
            }
            else
            {
                files[index] = file with { Compile = compile };
            }
        }
    }

    /// <summary>
    /// Whether Unity has written project files into <paramref name="root"/>: a solution or a <c>.csproj</c>. A fresh clone
    /// or a git worktree of a Unity project has none, because repositories ignore them.
    /// </summary>
    public static bool HasProjectFiles(string root)
    {
        try
        {
            return Directory.EnumerateFiles(root, "*.sln").Any() || Directory.EnumerateFiles(root, "*.csproj").Any();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>
    /// Finds the solution Unity writes: <c>&lt;folder name&gt;.sln</c>, or the only <c>.sln</c> in the root.
    /// </summary>
    internal static string? FindSolution(string root)
    {
        string named = Path.Combine(root, Path.GetFileName(root) + ".sln");
        if (File.Exists(named))
        {
            return named;
        }

        string[] solutions = Directory.GetFiles(root, "*.sln");
        return solutions.Length == 1 ? solutions[0] : null;
    }

    private static List<CsprojFile> Deduplicate(List<CsprojFile> files, List<SkippedProject> skipped, Dictionary<string, string> aliases)
    {
        HashSet<string> names = new(files.Select(f => f.Name), StringComparer.OrdinalIgnoreCase);
        Dictionary<string, string> projectsByFiles = new(StringComparer.Ordinal);
        List<CsprojFile> kept = [];
        IEnumerable<CsprojFile> ordered = files
            .Where(f => !f.Name.EndsWith(TestableSuffix, StringComparison.OrdinalIgnoreCase))
            .Concat(files.Where(f => f.Name.EndsWith(TestableSuffix, StringComparison.OrdinalIgnoreCase)));
        foreach (CsprojFile file in ordered)
        {
            if (file.Name.EndsWith(TestableSuffix, StringComparison.OrdinalIgnoreCase))
            {
                string original = file.Name[..^TestableSuffix.Length];
                if (names.Contains(original))
                {
                    skipped.Add(new SkippedProject(file.Name, file.Path, $"test copy of {original}"));
                    aliases[file.Name] = original;
                    continue;
                }
            }

            if (!file.Compile.IsEmpty)
            {
                string key = string.Join('\n', file.Compile.Select(p => PathUtilities.IsCaseInsensitive ? p.ToUpperInvariant() : p).Order(StringComparer.Ordinal));
                if (projectsByFiles.TryGetValue(key, out string? existing))
                {
                    skipped.Add(new SkippedProject(file.Name, file.Path, $"same source files as {existing}"));
                    aliases[file.Name] = existing;
                    continue;
                }

                projectsByFiles[key] = file.Name;
            }

            kept.Add(file);
        }

        return kept;
    }

    private static HashSet<string> FindUsedProjects(
        Dictionary<string, (CsprojFile File, ProjectKind Kind)> candidates,
        Dictionary<string, string> aliases)
    {
        HashSet<string> used = new(StringComparer.OrdinalIgnoreCase);
        Queue<string> pending = new(candidates.Where(c => c.Value.Kind == ProjectKind.Source).Select(c => c.Key));
        while (pending.TryDequeue(out string? name))
        {
            if (!used.Add(name))
            {
                continue;
            }

            foreach (string reference in candidates[name].File.ProjectReferences)
            {
                string target = aliases.GetValueOrDefault(reference, reference);
                if (candidates.ContainsKey(target) && !used.Contains(target))
                {
                    pending.Enqueue(target);
                }
            }
        }

        return used;
    }

    private (Dictionary<string, List<string>> Unlisted, List<string> Unassigned) AssignUnlistedFiles(
        string root,
        ProjectFileScan scan,
        ImmutableArray<AssemblyDefinitionFile> definitions,
        List<CsprojFile> readFiles,
        List<CsprojFile> kept,
        HashSet<string> used,
        Dictionary<string, (ProjectLoadMode Mode, string? AssemblyPath)> modes)
    {
        HashSet<string> listed = new(readFiles.SelectMany(f => f.Compile), PathComparer.Instance);
        UnityAssemblyRules rules = new(root, definitions);
        Dictionary<string, string> projectsByAssembly = new(StringComparer.Ordinal);
        foreach (CsprojFile file in kept.Where(f => used.Contains(f.Name) && modes[f.Name].Mode == ProjectLoadMode.Sources))
        {
            projectsByAssembly.TryAdd(file.AssemblyName, file.Name);
        }

        ConcurrentDictionary<string, List<string>> result = new(StringComparer.OrdinalIgnoreCase);
        List<string> unassigned = [];
        foreach (string path in scan.SourceFiles)
        {
            if (listed.Contains(path))
            {
                continue;
            }

            string? assemblyName = rules.GetAssemblyName(path);
            if (assemblyName is not null && projectsByAssembly.TryGetValue(assemblyName, out string? project))
            {
                result.GetOrAdd(project, _ => []).Add(path);
            }
            else
            {
                _logger.LogDebug("{Path}: no loaded project for assembly {Assembly}", path, assemblyName ?? "(none)");
                if (assemblyName is not null)
                {
                    // Unity compiles it, into an assembly the project files do not have.
                    unassigned.Add(path);
                }
            }
        }

        return (new Dictionary<string, List<string>>(result, StringComparer.OrdinalIgnoreCase), unassigned);
    }

    private static ImmutableArray<string> FindEditorConfigFiles(string root, ProjectFileScan scan)
    {
        List<string> above = [];
        string rootConfig = Path.Combine(root, ".editorconfig");
        bool stop = File.Exists(rootConfig) && EditorConfigFiles.IsRoot(rootConfig);
        string? directory = Path.GetDirectoryName(root);
        while (!stop && directory is not null)
        {
            string candidate = Path.Combine(directory, ".editorconfig");
            if (File.Exists(candidate))
            {
                above.Add(candidate);
                stop = EditorConfigFiles.IsRoot(candidate);
            }

            directory = Path.GetDirectoryName(directory);
        }

        above.Reverse();
        if (File.Exists(rootConfig))
        {
            above.Add(rootConfig);
        }

        return [.. above.Concat(scan.EditorConfigFiles.OrderBy(p => p.Length))];
    }
}

/// <summary>Helpers for <c>.editorconfig</c> files.</summary>
public static class EditorConfigFiles
{
    /// <summary>The file name.</summary>
    public const string FileName = ".editorconfig";

    /// <summary>Whether the file declares <c>root = true</c> before its first section.</summary>
    public static bool IsRoot(string path)
    {
        try
        {
            foreach (string line in SharedFiles.ReadLines(path))
            {
                string trimmed = line.Trim();
                if (trimmed.StartsWith('['))
                {
                    return false;
                }

                int equals = trimmed.IndexOf('=');
                if (equals > 0
                    && string.Equals(trimmed[..equals].Trim(), "root", StringComparison.OrdinalIgnoreCase)
                    && string.Equals(trimmed[(equals + 1)..].Trim(), "true", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }

        return false;
    }
}
