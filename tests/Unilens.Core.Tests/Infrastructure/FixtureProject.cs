using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Text;
using System.Text.Json;
using Basic.Reference.Assemblies;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Unilens.Projects;
using Unilens.Workspace;

namespace Unilens.Tests.Infrastructure;

/// <summary>
/// A copy of a fixture project from <c>Fixtures/&lt;name&gt;</c> in a temporary folder, ready to load: the Unity stubs
/// (<c>Fixtures/Stubs</c>) are compiled into <c>Library/UnityStubs/</c> and every package under
/// <c>Library/PackageCache/</c> with an <c>.asmdef</c> into <c>Library/ScriptAssemblies/</c>, as Unity would have done.
/// Tests may change the copy freely; <see cref="Dispose"/> deletes it.
/// </summary>
public sealed class FixtureProject : IDisposable
{
    /// <summary>The fixture every test uses unless it needs another.</summary>
    public const string Basic = "BasicProject";

    private static readonly ConcurrentDictionary<string, byte[]> CompiledAssemblies = new(StringComparer.Ordinal);
    private readonly List<ProjectSession> _sessions = [];

    private FixtureProject(string rootPath)
    {
        RootPath = rootPath;
    }

    /// <summary>The root of the copy: absolute, symbolic links resolved (macOS temp folders are links).</summary>
    public string RootPath { get; }

    /// <summary>The framework a Unity project compiles against: .NET Standard 2.1.</summary>
    public static ImmutableArray<MetadataReference> FrameworkReferences { get; } = [.. NetStandard21.References.All];

    /// <summary>The analyzers bundled with the tests, the same set the daemon ships in its <c>analyzers/</c> folder.</summary>
    public static string BundledAnalyzersDirectory { get; } = Path.Combine(AppContext.BaseDirectory, "analyzers");

    /// <summary>The folder with the fixture sources, in the test output.</summary>
    public static string FixturesDirectory { get; } = Path.Combine(AppContext.BaseDirectory, "Fixtures");

    /// <summary>Copies the fixture <paramref name="name"/> to a new temporary folder and builds its assemblies.</summary>
    public static FixtureProject Create(string name = Basic)
    {
        string source = Path.Combine(FixturesDirectory, name);
        if (!Directory.Exists(source))
        {
            throw new DirectoryNotFoundException($"No fixture '{name}' in {FixturesDirectory}");
        }

        string root = ResolveLinks(Directory.CreateTempSubdirectory("unilens-fixture-").FullName);
        CopyDirectory(source, root);
        FixtureProject project = new(root);
        project.BuildAssemblies();
        return project;
    }

    /// <summary>The absolute path of <paramref name="relativePath"/> (forward or back slashes).</summary>
    public string GetPath(string relativePath) =>
        Path.GetFullPath(Path.Combine(RootPath, relativePath.Replace('\\', '/')));

    /// <summary>The bytes of a file of the copy.</summary>
    public byte[] ReadBytes(string relativePath) => File.ReadAllBytes(GetPath(relativePath));

    /// <summary>The text of a file of the copy (a byte order mark is dropped).</summary>
    public string ReadText(string relativePath) => File.ReadAllText(GetPath(relativePath));

    /// <summary>Writes a file of the copy as UTF-8 without a byte order mark, creating folders.</summary>
    public string WriteText(string relativePath, string text) => WriteBytes(relativePath, Encoding.UTF8.GetBytes(text));

    /// <summary>Writes a file of the copy, creating folders, and moves its timestamp forward so a sync sees the change.</summary>
    public string WriteBytes(string relativePath, byte[] bytes)
    {
        string path = GetPath(relativePath);
        DateTime previous = File.Exists(path) ? File.GetLastWriteTimeUtc(path) : DateTime.MinValue;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, bytes);
        if (File.GetLastWriteTimeUtc(path) <= previous)
        {
            File.SetLastWriteTimeUtc(path, previous.AddSeconds(2));
        }

        return path;
    }

    /// <summary>
    /// A session over the copy, not started. By default it does not watch files (tests pass paths to sync explicitly)
    /// and does not warm up. The fixture disposes it.
    /// </summary>
    public ProjectSession CreateSession(
        UnilensConfiguration? configuration = null,
        bool watchFiles = false,
        bool warmUp = false,
        IProjectModelLoader? loader = null)
    {
        ProjectSession session = new(new ProjectSessionOptions
        {
            RootPath = RootPath,
            Configuration = configuration ?? UnilensConfiguration.Default,
            Loader = loader,
            BundledAnalyzersDirectory = BundledAnalyzersDirectory,
            ExtraMetadataReferences = FrameworkReferences,
            WatchFiles = watchFiles,
            WarmUp = warmUp,
        });
        _sessions.Add(session);
        return session;
    }

    /// <summary>Creates a session, loads it and asserts that the load succeeded.</summary>
    public async Task<ProjectSession> LoadAsync(
        UnilensConfiguration? configuration = null,
        bool watchFiles = false,
        bool warmUp = false,
        IProjectModelLoader? loader = null)
    {
        ProjectSession session = CreateSession(configuration, watchFiles, warmUp, loader);
        bool loaded = await session.WaitUntilLoadedAsync(TimeSpan.FromMinutes(2), TestContext.Current.CancellationToken);
        Assert.True(loaded, $"The fixture did not load: {session.State} {session.FailureMessage}");
        return session;
    }

    /// <summary>The loaded project with the given name (a project file name without extension).</summary>
    public static Project GetProject(Solution solution, string name) =>
        solution.Projects.SingleOrDefault(p => string.Equals(p.Name, name, StringComparison.Ordinal))
            ?? throw new InvalidOperationException($"No project '{name}' in the solution: {string.Join(", ", solution.Projects.Select(p => p.Name))}");

    /// <summary>The compiler errors of a project, formatted for an assertion message.</summary>
    public static async Task<ImmutableArray<Diagnostic>> GetErrorsAsync(Project project)
    {
        Compilation compilation = (await project.GetCompilationAsync(TestContext.Current.CancellationToken))!;
        return [.. compilation.GetDiagnostics(TestContext.Current.CancellationToken).Where(d => d.Severity == DiagnosticSeverity.Error)];
    }

    public void Dispose()
    {
        foreach (ProjectSession session in _sessions)
        {
            session.Dispose();
        }

        try
        {
            Directory.Delete(RootPath, recursive: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // A leftover temporary folder is harmless.
        }
    }

    private void BuildAssemblies()
    {
        string stubs = Path.Combine(RootPath, "Library", "UnityStubs");
        Directory.CreateDirectory(stubs);
        byte[] engine = Compile("UnityEngine", [Path.Combine(FixturesDirectory, "Stubs", "UnityEngine.cs")], []);
        File.WriteAllBytes(Path.Combine(stubs, "UnityEngine.dll"), engine);
        MetadataReference engineReference = MetadataReference.CreateFromImage(engine);
        byte[] editor = Compile("UnityEditor", [Path.Combine(FixturesDirectory, "Stubs", "UnityEditor.cs")], [engineReference]);
        File.WriteAllBytes(Path.Combine(stubs, "UnityEditor.dll"), editor);
        MetadataReference editorReference = MetadataReference.CreateFromImage(editor);

        string packageCache = Path.Combine(RootPath, "Library", "PackageCache");
        if (!Directory.Exists(packageCache))
        {
            return;
        }

        string scriptAssemblies = Path.Combine(RootPath, "Library", "ScriptAssemblies");
        Directory.CreateDirectory(scriptAssemblies);
        foreach (string asmdef in Directory.EnumerateFiles(packageCache, "*.asmdef", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
        {
            string name = ReadAssemblyName(asmdef);
            string[] sources = [.. Directory.EnumerateFiles(Path.GetDirectoryName(asmdef)!, "*.cs", SearchOption.AllDirectories).Order(StringComparer.Ordinal)];
            byte[] image = Compile(name, sources, [engineReference, editorReference]);
            File.WriteAllBytes(Path.Combine(scriptAssemblies, name + ".dll"), image);
        }
    }

    private static string ReadAssemblyName(string asmdefPath)
    {
        using JsonDocument document = JsonDocument.Parse(File.ReadAllText(asmdefPath));
        return document.RootElement.GetProperty("name").GetString()!;
    }

    private static byte[] Compile(string assemblyName, string[] sourcePaths, MetadataReference[] references)
    {
        string key = assemblyName + "|" + string.Join("|", sourcePaths.Select(p => File.ReadAllText(p)));
        return CompiledAssemblies.GetOrAdd(key, _ =>
        {
            SyntaxTree[] trees = [.. sourcePaths.Select(p => CSharpSyntaxTree.ParseText(File.ReadAllText(p), path: p))];
            CSharpCompilation compilation = CSharpCompilation.Create(
                assemblyName,
                trees,
                [.. FrameworkReferences, .. references],
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Disable));
            using MemoryStream stream = new();
            Microsoft.CodeAnalysis.Emit.EmitResult result = compilation.Emit(stream);
            if (!result.Success)
            {
                throw new InvalidOperationException(
                    $"Fixture assembly {assemblyName} does not compile:\n" + string.Join("\n", result.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error)));
            }

            return stream.ToArray();
        });
    }

    private static void CopyDirectory(string source, string destination)
    {
        Directory.CreateDirectory(destination);
        foreach (string directory in Directory.EnumerateDirectories(source, "*", SearchOption.AllDirectories))
        {
            Directory.CreateDirectory(Path.Combine(destination, Path.GetRelativePath(source, directory)));
        }

        foreach (string file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            File.Copy(file, Path.Combine(destination, Path.GetRelativePath(source, file)));
        }
    }

    private static string ResolveLinks(string path)
    {
        string full = Path.GetFullPath(path);
        string root = Path.GetPathRoot(full)!;
        string current = root;
        foreach (string segment in full[root.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            string next = Path.Combine(current, segment);
            FileSystemInfo? target = new DirectoryInfo(next).ResolveLinkTarget(returnFinalTarget: true);
            current = target?.FullName ?? next;
        }

        return current;
    }
}
