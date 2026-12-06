using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Reflection;
using System.Runtime.Loader;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.Extensions.Logging;
using Unilens.Projects;

namespace Unilens.Workspace;

/// <summary>Where an analyzer assembly comes from.</summary>
public enum AnalyzerOrigin
{
    /// <summary>Listed by a project file (Unity's source generators, package analyzers).</summary>
    Project,

    /// <summary>Shipped with Unilens (Microsoft.Unity.Analyzers, C# code style).</summary>
    Bundled,

    /// <summary>Listed in <c>unilens.json</c> (<c>analyzers.paths</c>).</summary>
    Configuration,
}

/// <summary>An analyzer assembly in use.</summary>
/// <param name="Path">The assembly file.</param>
/// <param name="Origin">Where it comes from.</param>
/// <param name="Error">The load error, or <c>null</c> when it loaded (or was not needed yet).</param>
public sealed record AnalyzerAssemblyInfo(string Path, AnalyzerOrigin Origin, string? Error);

/// <summary>
/// The analyzer and source generator assemblies of a daemon. Each path has one shared <see cref="AnalyzerFileReference"/>,
/// so projects that list the same generator share it; assemblies load once per folder.
/// </summary>
public sealed class AnalyzerCatalog
{
    /// <summary>The default folder of bundled analyzers: <c>analyzers/</c> next to the executable.</summary>
    public static string DefaultBundledDirectory => Path.Combine(AppContext.BaseDirectory, "analyzers");

    private readonly ConcurrentDictionary<string, AnalyzerFileReference> _references = new(PathComparer.Instance);
    private readonly ConcurrentDictionary<string, AnalyzerAssemblyInfo> _infos = new(PathComparer.Instance);
    private readonly SharedAnalyzerAssemblyLoader _loader = new();
    private readonly ILogger _logger;

    /// <param name="bundledDirectory">The folder of bundled analyzers, or <c>null</c> for none.</param>
    /// <param name="settings">The <c>analyzers</c> settings.</param>
    /// <param name="logger">The log.</param>
    public AnalyzerCatalog(string? bundledDirectory, AnalyzerSettings settings, ILogger logger)
    {
        _logger = logger;
        List<AnalyzerReference> common = [];
        if (bundledDirectory is not null && Directory.Exists(bundledDirectory))
        {
            foreach (string path in Directory.EnumerateFiles(bundledDirectory, "*.dll").Order(StringComparer.Ordinal))
            {
                string name = Path.GetFileName(path);
                bool isUnity = name.StartsWith("Microsoft.Unity.Analyzers", StringComparison.OrdinalIgnoreCase);
                bool isCodeStyle = name.Contains("CodeStyle", StringComparison.OrdinalIgnoreCase);
                if ((isUnity && settings.Unity) || (isCodeStyle && settings.CodeStyle))
                {
                    common.Add(GetReference(path, AnalyzerOrigin.Bundled));
                }
                else if (!isUnity && !isCodeStyle)
                {
                    // Other assemblies in the folder are dependencies of the bundled analyzers.
                    _loader.AddDependencyLocation(path);
                }
            }
        }
        else if (bundledDirectory is not null)
        {
            _logger.LogWarning("Bundled analyzers folder {Path} does not exist", bundledDirectory);
        }

        foreach (string path in settings.Paths)
        {
            if (File.Exists(path))
            {
                common.Add(GetReference(path, AnalyzerOrigin.Configuration));
            }
            else
            {
                _infos[path] = new AnalyzerAssemblyInfo(path, AnalyzerOrigin.Configuration, "file not found");
                _logger.LogWarning("Analyzer {Path} from {File} does not exist", path, UnilensConfiguration.FileName);
            }
        }

        CommonReferences = [.. common];
    }

    /// <summary>The analyzers every source project gets: bundled ones and those from <c>unilens.json</c>.</summary>
    public ImmutableArray<AnalyzerReference> CommonReferences { get; }

    /// <summary>Every analyzer assembly in use with its load state.</summary>
    public IReadOnlyList<AnalyzerAssemblyInfo> Assemblies =>
        [.. _infos.Values.OrderBy(i => i.Origin).ThenBy(i => Path.GetFileName(i.Path), StringComparer.OrdinalIgnoreCase)];

    /// <summary>The analyzer references of a project: those its project file lists, then the common ones.</summary>
    public ImmutableArray<AnalyzerReference> GetProjectReferences(IEnumerable<string> projectAnalyzerPaths) =>
        [.. projectAnalyzerPaths.Select(path => (AnalyzerReference)GetReference(path, AnalyzerOrigin.Project)).Concat(CommonReferences)];

    /// <summary>The shared reference for an analyzer assembly path.</summary>
    public AnalyzerFileReference GetReference(string path, AnalyzerOrigin origin)
    {
        return _references.GetOrAdd(path, key =>
        {
            _loader.AddDependencyLocation(key);
            AnalyzerFileReference reference = new(key, _loader);
            _infos[key] = new AnalyzerAssemblyInfo(key, origin, null);
            reference.AnalyzerLoadFailed += (_, args) =>
            {
                _infos[key] = new AnalyzerAssemblyInfo(key, origin, args.Message);
                _logger.LogWarning("Analyzer {Path} failed to load: {Message}", key, args.Message);
            };
            return reference;
        });
    }

    /// <summary>
    /// Loads analyzer assemblies with one load context per folder, so a generator at a new path (a package or editor
    /// upgraded while the daemon runs) loads its own code instead of the same-named assembly from the old path. Projects
    /// that list the same generator share it. Assemblies the host already has (Roslyn, the framework) come from the
    /// host so analyzers bind to the running compiler; other dependencies are found in the analyzer's own folder, then
    /// next to the analyzers that were registered.
    /// </summary>
    private sealed class SharedAnalyzerAssemblyLoader : IAnalyzerAssemblyLoader
    {
        private readonly ConcurrentDictionary<string, string> _pathsBySimpleName = new(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<string, AnalyzerLoadContext> _contexts = new(PathComparer.Instance);

        public void AddDependencyLocation(string fullPath)
        {
            // The newest registration wins: after an upgrade the old path may be gone.
            _pathsBySimpleName[Path.GetFileNameWithoutExtension(fullPath)] = fullPath;
        }

        public Assembly LoadFromPath(string fullPath)
        {
            string folder = Path.GetDirectoryName(fullPath) ?? string.Empty;
            AnalyzerLoadContext context = _contexts.GetOrAdd(folder, key => new AnalyzerLoadContext(key, _pathsBySimpleName));
            string simpleName = Path.GetFileNameWithoutExtension(fullPath);
            lock (context)
            {
                return context.FindLoaded(simpleName) ?? context.LoadFromAssemblyPath(fullPath);
            }
        }
    }

    private sealed class AnalyzerLoadContext : AssemblyLoadContext
    {
        private static readonly HashSet<string> HostAssemblies = ReadHostAssemblies();
        private readonly string _folder;
        private readonly ConcurrentDictionary<string, string> _pathsBySimpleName;

        public AnalyzerLoadContext(string folder, ConcurrentDictionary<string, string> pathsBySimpleName)
            : base($"Unilens analyzers {folder}", isCollectible: false)
        {
            _folder = folder;
            _pathsBySimpleName = pathsBySimpleName;
        }

        public Assembly? FindLoaded(string simpleName) =>
            Assemblies.FirstOrDefault(a => string.Equals(a.GetName().Name, simpleName, StringComparison.OrdinalIgnoreCase));

        protected override Assembly? Load(AssemblyName assemblyName)
        {
            string? name = assemblyName.Name;
            if (name is null || HostAssemblies.Contains(name))
            {
                return null;
            }

            if (FindLoaded(name) is { } loaded)
            {
                return loaded;
            }

            string local = Path.Combine(_folder, name + ".dll");
            if (File.Exists(local))
            {
                return LoadFromAssemblyPath(local);
            }

            return _pathsBySimpleName.TryGetValue(name, out string? path) && File.Exists(path) ? LoadFromAssemblyPath(path) : null;
        }

        private static HashSet<string> ReadHostAssemblies()
        {
            HashSet<string> names = new(StringComparer.OrdinalIgnoreCase);
            if (AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") is string list)
            {
                foreach (string path in list.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
                {
                    names.Add(Path.GetFileNameWithoutExtension(path));
                }
            }

            foreach (Assembly assembly in Default.Assemblies)
            {
                if (assembly.GetName().Name is { } name)
                {
                    names.Add(name);
                }
            }

            return names;
        }
    }
}
