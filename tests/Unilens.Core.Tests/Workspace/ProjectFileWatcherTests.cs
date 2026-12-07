using System.Collections.Concurrent;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.Extensions.Logging.Abstractions;
using Unilens.Tests.Infrastructure;
using Unilens.Workspace;

namespace Unilens.Tests.Workspace;

/// <summary>
/// The file watcher against real file system events: which paths a save marks, and the folders Unity deletes and
/// recreates while they are watched.
/// </summary>
public sealed class ProjectFileWatcherTests : IDisposable
{
    private static readonly TimeSpan EventTimeout = TimeSpan.FromSeconds(20);

    private readonly FixtureProject _fixture = FixtureProject.Create();
    private readonly ConcurrentQueue<FileChange> _raised = new();

    public void Dispose() => _fixture.Dispose();

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task SavedScriptsMarkThemselvesButNotTheirFolders()
    {
        using ProjectFileWatcher watcher = StartWatcher();

        // A new script; a script saved the way Unity and editors save, through a temporary file moved over it; and a
        // script directly in Assets/, so the root's watcher sees Assets/ itself change.
        string created = _fixture.WriteText("Assets/Scripts/Abilities/Dash.cs", "namespace Game { public class Dash { } }");
        string saved = _fixture.GetPath("Assets/Scripts/Player.cs");
        File.WriteAllText(saved + ".tmp", File.ReadAllText(saved) + "\n");
        File.Move(saved + ".tmp", saved, overwrite: true);
        string top = _fixture.WriteText("Assets/Top.cs", "public class Top { }");
        await WaitForPendingEventsAsync();

        DirtyPaths dirty = watcher.TakeDirty();
        Assert.Contains(created, dirty.Paths);
        Assert.Contains(saved, dirty.Paths);
        Assert.Contains(top, dirty.Paths);
        Assert.DoesNotContain(dirty.Paths, Directory.Exists);
        Assert.DoesNotContain(_raised, change => change.Kind == FileChangeKind.Changed && Directory.Exists(change.FullPath));
    }

    [Fact]
    public async Task FoldersCreatedRenamedAndDeletedAreStillMarked()
    {
        using ProjectFileWatcher watcher = StartWatcher();
        string created = _fixture.GetPath("Assets/Feature");
        string renamed = _fixture.GetPath("Assets/Moved");

        Directory.CreateDirectory(created);
        await WaitUntilMarkedAsync(watcher, created);
        Directory.Move(created, renamed);
        await WaitUntilMarkedAsync(watcher, created, renamed);
        Directory.Delete(renamed);
        await WaitUntilMarkedAsync(watcher, renamed);
    }

    [Fact]
    public async Task ScriptAssembliesDeletedAndRecreatedAreWatchedAgain()
    {
        ProjectSession session = await _fixture.LoadAsync(watchFiles: true);
        string folder = _fixture.GetPath("Library/ScriptAssemblies");
        string tools = Path.Combine(folder, "Example.Tools.dll");
        await WaitForTypeAsync(session, "Example.Tools.MathTools");

        // Unity deletes the folder and writes it again.
        Directory.Delete(folder, recursive: true);
        Directory.CreateDirectory(folder);
        File.WriteAllBytes(tools, CompileTools("Recreated"));
        await WaitForTypeAsync(session, "Example.Tools.Recreated");

        // Its next compilation replaces the assembly in the new folder.
        UnityFileOperations.Replace(tools, CompileTools("Recompiled"));
        await WaitForTypeAsync(session, "Example.Tools.Recompiled");
    }

    [Fact]
    public async Task LibraryDeletedAndRecreatedIsWatchedAgain()
    {
        ProjectSession session = await _fixture.LoadAsync(watchFiles: true);
        string library = _fixture.GetPath("Library");
        string backup = _fixture.GetPath("Library.backup");
        await WaitForTypeAsync(session, "Example.Tools.MathTools");

        // A user deletes Library/ to make Unity import everything again; Unity then writes it anew.
        CopyDirectory(library, backup);
        Directory.Delete(library, recursive: true);
        CopyDirectory(backup, library);
        File.WriteAllBytes(_fixture.GetPath("Library/ScriptAssemblies/Example.Tools.dll"), CompileTools("Reimported"));
        await WaitForTypeAsync(session, "Example.Tools.Reimported");

        UnityFileOperations.Replace(_fixture.GetPath("Library/ScriptAssemblies/Example.Tools.dll"), CompileTools("Recompiled"));
        await WaitForTypeAsync(session, "Example.Tools.Recompiled");
    }

    [Fact]
    public async Task LibraryCanBeRenamedWhileWatchedAndIsWatchedAgainWhenItIsBack()
    {
        // On Windows a folder cannot be renamed while a handle is open on a folder below it: a watcher of
        // Library/ScriptAssemblies would refuse this, and with it Unity's deletion and recreation of that folder where a
        // deleted folder lingers until its last handle closes.
        ProjectSession session = await _fixture.LoadAsync(watchFiles: true);
        string library = _fixture.GetPath("Library");
        await WaitForTypeAsync(session, "Example.Tools.MathTools");

        Directory.Move(library, library + ".moved");
        Directory.Move(library + ".moved", library);
        UnityFileOperations.Replace(_fixture.GetPath("Library/ScriptAssemblies/Example.Tools.dll"), CompileTools("AfterMove"));

        await WaitForTypeAsync(session, "Example.Tools.AfterMove");
    }

    [Fact]
    public async Task OnlyScriptAssembliesIsReportedFromLibrary()
    {
        using ProjectFileWatcher watcher = StartWatcher();
        string library = _fixture.GetPath("Library");
        string scriptAssemblies = _fixture.GetPath("Library/ScriptAssemblies");

        // Unity's caches, then an assembly: one watcher reports its events in order, so the assembly comes last.
        _fixture.WriteText("Library/Bee/artifacts/Cache.dll", "not an assembly");
        _fixture.WriteText("Library/Artifacts/3f/3f1a.info", "imported");
        string assembly = _fixture.WriteText("Library/ScriptAssemblies/Late.dll", "not an assembly");
        HashSet<string> marked = await WaitUntilMarkedAsync(watcher, assembly);

        Assert.All(
            marked.Concat(_raised.Select(change => change.FullPath)).Where(path => PathUtilities.IsUnder(path, library)),
            path => Assert.True(PathUtilities.IsUnder(path, scriptAssemblies), path));
    }

    [Fact]
    public void AWatcherThatStopsOnAFolderThatStillExistsIsNotReplaced()
    {
        // On a share that refuses change notification every new watcher would stop at once; replacing it at every sync
        // would rescan everything each time.
        using ProjectFileWatcher watcher = StartWatcher();
        watcher.TakeDirty();
        string assets = _fixture.GetPath("Assets");

        watcher.OnError(assets, new System.ComponentModel.Win32Exception(5));

        Assert.True(watcher.TakeDirty().Overflow);
        Assert.Empty(watcher.Start());
        Assert.False(watcher.TakeDirty().Overflow);
        watcher.OnError(assets, new System.ComponentModel.Win32Exception(5));
        Assert.Empty(watcher.Start());
    }

    [Fact]
    public void AnOverflowOfLibrarysWatcherComparesTheAssembliesOnly()
    {
        using ProjectFileWatcher watcher = StartWatcher();
        watcher.TakeDirty();
        string scriptAssemblies = _fixture.GetPath("Library/ScriptAssemblies");

        watcher.OnError(_fixture.GetPath("Library"), new InternalBufferOverflowException(), scriptAssemblies);

        DirtyPaths dirty = watcher.TakeDirty();
        Assert.False(dirty.Overflow);
        Assert.Equal(
            Directory.GetFiles(scriptAssemblies, "*.dll").Order(StringComparer.Ordinal),
            dirty.Paths.Order(StringComparer.Ordinal));
        Assert.DoesNotContain(_raised, change => change.Kind == FileChangeKind.Overflow);
    }

    [Fact]
    public async Task AWatchedProjectCanBeDeleted()
    {
        // As git worktree remove does while the worktree's daemon runs. (On Windows the watchers keep the project from
        // being renamed or moved, a folder above a watched one included; deleting works.)
        ProjectSession session = await _fixture.LoadAsync(watchFiles: true);
        Assert.True(session.Watcher.IsRunning);

        Directory.Delete(_fixture.RootPath, recursive: true);

        Assert.False(Directory.Exists(_fixture.RootPath));
    }

    private ProjectFileWatcher StartWatcher()
    {
        ProjectFileWatcher watcher = new(_fixture.RootPath, NullLogger.Instance);
        watcher.Changed += _raised.Enqueue;
        Assert.NotEmpty(watcher.Start());
        return watcher;
    }

    /// <summary>
    /// Waits until the watchers of Assets/ and of the root have delivered every event of the changes made so far:
    /// each watcher reports its events in order, so a file written after them arrives last.
    /// </summary>
    private async Task WaitForPendingEventsAsync()
    {
        string[] markers =
        [
            _fixture.WriteText("Assets/Scripts/Abilities/zz-marker.txt", "marker"),
            _fixture.WriteText("zz-marker.txt", "marker"),
        ];
        await WaitUntilAsync(() => markers.All(marker => _raised.Any(change => PathComparer.Instance.Equals(change.FullPath, marker))), "the markers are seen");
    }

    /// <summary>Waits until every path in <paramref name="paths"/> is marked, and returns every path marked meanwhile.</summary>
    private static async Task<HashSet<string>> WaitUntilMarkedAsync(ProjectFileWatcher watcher, params string[] paths)
    {
        HashSet<string> marked = new(PathComparer.Instance);
        await WaitUntilAsync(
            () =>
            {
                marked.UnionWith(watcher.TakeDirty().Paths);
                return paths.All(marked.Contains);
            },
            string.Join(", ", paths) + " are marked");
        return marked;
    }

    private static async Task WaitForTypeAsync(ProjectSession session, string typeName)
    {
        DateTime deadline = DateTime.UtcNow + EventTimeout;
        while (true)
        {
            Solution solution = await session.GetSynchronizedSolutionAsync(null, Token);
            Compilation compilation = (await FixtureProject.GetProject(solution, "Assembly-CSharp").GetCompilationAsync(Token))!;
            if (compilation.GetTypeByMetadataName(typeName) is not null)
            {
                return;
            }

            Assert.True(DateTime.UtcNow < deadline, $"The workspace did not see {typeName} in time");
            await Task.Delay(100, Token);
        }
    }

    private static async Task WaitUntilAsync(Func<bool> condition, string description)
    {
        DateTime deadline = DateTime.UtcNow + EventTimeout;
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, $"Timed out waiting until {description}");
            await Task.Delay(50, Token);
        }
    }

    private byte[] CompileTools(string addedType)
    {
        string source = _fixture.ReadText("Library/PackageCache/com.example.tools@1.0.0/Runtime/MathTools.cs")
            + $"\nnamespace Example.Tools {{ public static class {addedType} {{ }} }}\n";
        CSharpCompilation compilation = CSharpCompilation.Create(
            "Example.Tools",
            [CSharpSyntaxTree.ParseText(source, cancellationToken: Token)],
            FixtureProject.FrameworkReferences,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        using MemoryStream stream = new();
        Microsoft.CodeAnalysis.Emit.EmitResult result = compilation.Emit(stream, cancellationToken: Token);
        Assert.True(result.Success, string.Join("\n", result.Diagnostics));
        return stream.ToArray();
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
}
