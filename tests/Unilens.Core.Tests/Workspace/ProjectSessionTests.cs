using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Unilens.Assets;
using Unilens.Projects;
using Unilens.Tests.Infrastructure;
using Unilens.Tools;
using Unilens.Workspace;

namespace Unilens.Tests.Workspace;

public sealed class ProjectSessionTests : IDisposable
{
    private readonly FixtureProject _fixture = FixtureProject.Create();

    public void Dispose() => _fixture.Dispose();

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task LoadsSourceProjectsWithoutCompilerErrors()
    {
        ProjectSession session = await _fixture.LoadAsync();
        Solution solution = session.CurrentSolution;

        Assert.Equal(SessionState.Ready, session.State);
        Assert.Equal(
            ["Assembly-CSharp", "Assembly-CSharp-Editor", "Assembly-CSharp-Editor-firstpass", "Assembly-CSharp-firstpass", "Game.Core"],
            solution.Projects.Select(p => p.Name).Order(StringComparer.Ordinal));
        foreach (Project project in solution.Projects)
        {
            Assert.Empty(await FixtureProject.GetErrorsAsync(project));
        }
    }

    [Fact]
    public async Task AppliesProjectSettingsToTheCompilation()
    {
        ProjectSession session = await _fixture.LoadAsync();
        Project project = FixtureProject.GetProject(session.CurrentSolution, "Assembly-CSharp");

        CSharpParseOptions parseOptions = (CSharpParseOptions)project.ParseOptions!;
        Assert.Equal(LanguageVersion.CSharp9, parseOptions.SpecifiedLanguageVersion);
        Assert.Contains("UNITY_EDITOR", parseOptions.PreprocessorSymbolNames);
        Assert.Equal("Assembly-CSharp", project.AssemblyName);
        Assert.Equal(ProjectKind.Source, session.GetProjectKind(project.Id));
        Assert.Equal(ReportDiagnostic.Suppress, project.CompilationOptions!.SpecificDiagnosticOptions["CS0169"]);
        Assert.Equal(6, project.DocumentIds.Count);
    }

    [Fact]
    public async Task FindsDocumentsByAbsoluteOrRelativePath()
    {
        ProjectSession session = await _fixture.LoadAsync();

        Document document = Assert.Single(session.FindDocuments(session.CurrentSolution, "Assets/Scripts/Player.cs"));
        Assert.Equal(_fixture.GetPath("Assets/Scripts/Player.cs"), document.FilePath);
        Assert.Single(session.FindDocuments(session.CurrentSolution, _fixture.GetPath("Assets/Scripts/Player.cs")));
        Assert.Empty(session.FindDocuments(session.CurrentSolution, "Assets/Scripts/Nothing.cs"));
        Assert.Equal("Assets/Scripts/Player.cs", session.ToRelativePath(document.FilePath!));
        Assert.Equal(document.FilePath, session.ToAbsolutePath("Assets/Scripts/Player.cs"));
    }

    [Fact]
    public async Task WarmUpCompilesEverySourceProject()
    {
        ProjectSession session = await _fixture.LoadAsync(warmUp: true);

        DateTime deadline = DateTime.UtcNow.AddMinutes(2);
        while (session.WarmUp is null && DateTime.UtcNow < deadline)
        {
            await Task.Delay(50, Token);
        }

        WarmUpResult warmUp = Assert.IsType<WarmUpResult>(session.WarmUp);
        Assert.Equal(5, warmUp.Projects.Length);
        Assert.All(warmUp.Projects, p => Assert.Equal(0, p.ErrorCount));
    }

    [Fact]
    public async Task GetReadySolutionLoadsOnFirstUse()
    {
        ProjectSession session = _fixture.CreateSession();

        ReadySolution ready = await session.GetReadySolutionAsync(["Assets/Scripts/Player.cs"], Token);

        Assert.True(ready.IsReady);
        Assert.Null(ready.NotReadyMessage);
        Assert.Equal(SessionState.Ready, session.State);
        Assert.NotNull(session.LoadDuration);
    }

    [Fact]
    public async Task SaysThatNoCodeIsLoadedWithoutProjectFilesInsteadOfFindingNothing()
    {
        ProjectSession session = await _fixture.LoadAsync();
        Assert.Null(session.DescribeMissingCode());
        Assert.True((await ToolSupport.PrepareAsync(session, null, Token)).IsReady);

        // A git worktree or a fresh clone: the repository ignores the files Unity generates.
        foreach (string file in Directory.EnumerateFiles(_fixture.RootPath).Where(f => f.EndsWith(".csproj", StringComparison.Ordinal) || f.EndsWith(".sln", StringComparison.Ordinal)))
        {
            File.Delete(file);
        }

        await session.ReloadAsync(Token);

        Assert.Equal(SessionState.Ready, session.State);
        string missing = Assert.IsType<string>(session.DescribeMissingCode());
        Assert.StartsWith(ProjectSession.NoCodeMessagePrefix, missing, StringComparison.Ordinal);
        Assert.Contains("has not generated the .sln and .csproj files", missing, StringComparison.Ordinal);
        ReadySolution forCode = await ToolSupport.PrepareAsync(session, null, Token);
        Assert.Equal(missing, forCode.NotReadyMessage);
        Assert.True((await ToolSupport.PrepareAsync(session, null, Token, requireCode: false)).IsReady);
    }

    [Fact]
    public async Task SyncPicksUpAnEditedFile()
    {
        ProjectSession session = await _fixture.LoadAsync();
        _fixture.WriteText("Assets/Scripts/Spawner.cs", "namespace Game { public class Spawner { public int Edited; } }");

        Solution solution = await session.GetSynchronizedSolutionAsync(["Assets/Scripts/Spawner.cs"], Token);

        Document document = Assert.Single(session.FindDocuments(solution, "Assets/Scripts/Spawner.cs"));
        Assert.Contains("Edited", (await document.GetTextAsync(Token)).ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task SyncAddsAndRemovesFilesByUnityRules()
    {
        ProjectSession session = await _fixture.LoadAsync();
        _fixture.WriteText("Assets/Scripts/Added.cs", "namespace Game { public class Added { } }");
        _fixture.WriteText("Assets/Game/Core/AddedCore.cs", "namespace Game.Core { public class AddedCore { } }");
        File.Delete(_fixture.GetPath("Assets/Scripts/HealButton.cs"));

        Solution solution = await session.GetSynchronizedSolutionAsync(
            ["Assets/Scripts/Added.cs", "Assets/Game/Core/AddedCore.cs", "Assets/Scripts/HealButton.cs"],
            Token);

        Assert.Equal("Assembly-CSharp", Assert.Single(session.FindDocuments(solution, "Assets/Scripts/Added.cs")).Project.Name);
        Assert.Equal("Game.Core", Assert.Single(session.FindDocuments(solution, "Assets/Game/Core/AddedCore.cs")).Project.Name);
        Assert.Empty(session.FindDocuments(solution, "Assets/Scripts/HealButton.cs"));
    }

    [Fact]
    public async Task SyncOfAFolderFindsNewFilesInIt()
    {
        ProjectSession session = await _fixture.LoadAsync();
        _fixture.WriteText("Assets/Scripts/NewFolder/One.cs", "namespace Game { public class One { } }");
        _fixture.WriteText("Assets/Scripts/NewFolder/Two.cs", "namespace Game { public class Two { } }");

        Solution solution = await session.GetSynchronizedSolutionAsync(["Assets/Scripts/NewFolder"], Token);

        Assert.Single(session.FindDocuments(solution, "Assets/Scripts/NewFolder/One.cs"));
        Assert.Single(session.FindDocuments(solution, "Assets/Scripts/NewFolder/Two.cs"));
    }

    [Fact]
    public async Task AChangedProjectFileReloadsTheModel()
    {
        ProjectSession session = await _fixture.LoadAsync();
        string csproj = _fixture.ReadText("Assembly-CSharp.csproj")
            .Replace("<DefineConstants>UNITY_6000_0_40;", "<DefineConstants>FIXTURE_FLAG;UNITY_6000_0_40;", StringComparison.Ordinal);
        _fixture.WriteBytes("Assembly-CSharp.csproj", [.. Encoding.UTF8.GetPreamble(), .. Encoding.UTF8.GetBytes(csproj)]);

        Solution solution = await session.GetSynchronizedSolutionAsync(["Assembly-CSharp.csproj"], Token);

        Project project = FixtureProject.GetProject(solution, "Assembly-CSharp");
        Assert.Contains("FIXTURE_FLAG", ((CSharpParseOptions)project.ParseOptions!).PreprocessorSymbolNames);
        Assert.Contains("FIXTURE_FLAG", session.Model!.FindProject("Assembly-CSharp")!.Defines);
        Assert.Empty(await FixtureProject.GetErrorsAsync(project));
    }

    [Fact]
    public async Task AnUnchangedSyncKeepsTheSameSolution()
    {
        ProjectSession session = await _fixture.LoadAsync();
        Solution before = await session.GetSynchronizedSolutionAsync(null, Token);

        Solution after = await session.GetSynchronizedSolutionAsync(["Assets/Scripts/Player.cs", "Assembly-CSharp.csproj"], Token);

        Assert.Same(before, after);
    }

    [Fact(Timeout = TestTimeouts.Watcher)]
    public async Task WatcherMarksChangedFilesForTheNextSync()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        ProjectSession session = await _fixture.LoadAsync(watchFiles: true);
        _fixture.WriteText("Assets/Scripts/Watched.cs", "namespace Game { public class Watched { } }");

        DateTime deadline = DateTime.UtcNow.AddSeconds(20);
        Solution solution = session.CurrentSolution;
        while (session.FindDocuments(solution, "Assets/Scripts/Watched.cs").IsEmpty && DateTime.UtcNow < deadline)
        {
            await Task.Delay(100, cancellationToken);
            solution = await session.GetSynchronizedSolutionAsync(null, cancellationToken);
        }

        Assert.Single(session.FindDocuments(solution, "Assets/Scripts/Watched.cs"));
    }

    [Fact]
    public async Task ReadsEditorConfigOptionsForAPath()
    {
        ProjectSession session = await _fixture.LoadAsync();

        IReadOnlyDictionary<string, string> scripts = session.GetEditorConfigOptions(_fixture.GetPath("Assets/Scripts/Player.cs"));
        IReadOnlyDictionary<string, string> core = session.GetEditorConfigOptions(_fixture.GetPath("Assets/Game/Core/Stats.cs"));

        Assert.Equal("crlf", scripts["end_of_line"]);
        Assert.Equal("false", scripts["insert_final_newline"]);
        Assert.False(core.ContainsKey("end_of_line"));
        Assert.Equal("4", core["indent_size"]);
    }

    [Fact]
    public async Task ACancelledReloadLeavesTheSessionUsable()
    {
        ProjectSession session = await _fixture.LoadAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => session.ReloadAsync(new CancellationToken(canceled: true)));

        ReadySolution ready = await session.GetReadySolutionAsync(["Assets/Scripts/Player.cs"], Token);
        Assert.True(ready.IsReady, ready.NotReadyMessage);
        await session.ReloadAsync(Token);
        Assert.Equal(SessionState.Ready, session.State);
        Assert.Single(session.FindDocuments(session.CurrentSolution, "Assets/Scripts/Player.cs"));
    }

    [Fact]
    public async Task AFailedSyncKeepsItsChangesForTheNextOne()
    {
        HookedLoader loader = new()
        {
            AfterLoad = call =>
            {
                if (call == 2)
                {
                    throw new IOException("the solution is being written");
                }
            },
        };
        ProjectSession session = await _fixture.LoadAsync(loader: loader);
        AddDefine("Game.Core.csproj", "SYNC_FLAG");
        session.Watcher.MarkDirty(_fixture.GetPath("Game.Core.csproj"));

        Solution failed = await session.GetSynchronizedSolutionAsync(null, Token);

        Assert.DoesNotContain("SYNC_FLAG", GetDefines(failed, "Game.Core"));
        Assert.True(session.Watcher.HasDirty);
        Solution retried = await session.GetSynchronizedSolutionAsync(null, Token);
        Assert.Contains("SYNC_FLAG", GetDefines(retried, "Game.Core"));
        Assert.Equal(3, loader.Calls);
    }

    [Fact]
    public async Task ARequestDuringAnotherRequestsSyncWaitsForItsSolution()
    {
        using ManualResetEventSlim syncing = new();
        using ManualResetEventSlim release = new();
        HookedLoader loader = BlockingSecondLoad(syncing, release);
        ProjectSession session = await _fixture.LoadAsync(loader: loader);
        // A branch switch: the project file changed and the watcher saw it.
        AddDefine("Game.Core.csproj", "SWITCH_FLAG");
        session.Watcher.MarkDirty(_fixture.GetPath("Game.Core.csproj"));
        try
        {
            Task<Solution> first = Task.Run(() => session.GetSynchronizedSolutionAsync(null, Token), Token);
            Assert.True(syncing.Wait(TimeSpan.FromSeconds(30), Token));
            // The first request took every dirty path; the second names no file and sees none.
            Assert.False(session.Watcher.HasDirty);

            Task<Solution> second = session.GetSynchronizedSolutionAsync(null, Token);

            Assert.False(second.IsCompleted);
            Assert.False(await session.TrySynchronizeAsync(TimeSpan.FromMilliseconds(50), Token));
            release.Set();
            Assert.Contains("SWITCH_FLAG", GetDefines(await first, "Game.Core"));
            Assert.Contains("SWITCH_FLAG", GetDefines(await second, "Game.Core"));
            Assert.True(await session.TrySynchronizeAsync(TimeSpan.FromSeconds(5), Token));
        }
        finally
        {
            release.Set();
        }
    }

    [Fact]
    public async Task WorkspaceStatusDuringAnotherRequestsSyncReportsTheNewFiles()
    {
        using ManualResetEventSlim syncing = new();
        using ManualResetEventSlim release = new();
        HookedLoader loader = BlockingSecondLoad(syncing, release);
        ProjectSession session = await _fixture.LoadAsync(loader: loader);
        WorkspaceTools tools = new(session, new NullUnityAssetIndex());
        Assert.Contains("(1 not in the project files yet", await tools.WorkspaceStatus(Token), StringComparison.Ordinal);
        AddDefine("Game.Core.csproj", "SWITCH_FLAG");
        session.Watcher.MarkDirty(_fixture.GetPath("Game.Core.csproj"));
        session.Watcher.MarkDirty(_fixture.WriteText("Assets/Scripts/Switched.cs", "namespace Game { public class Switched { } }"));
        try
        {
            Task<Solution> first = Task.Run(() => session.GetSynchronizedSolutionAsync(null, Token), Token);
            Assert.True(syncing.Wait(TimeSpan.FromSeconds(30), Token));

            Task<string> status = tools.WorkspaceStatus(Token);

            Assert.False(status.IsCompleted);
            release.Set();
            string text = await status;
            Assert.Contains("(2 not in the project files yet", text, StringComparison.Ordinal);
            Assert.DoesNotContain("still being applied", text, StringComparison.Ordinal);
            await first;
        }
        finally
        {
            release.Set();
        }
    }

    [Fact]
    public async Task AProjectFileWrittenDuringTheLoadIsAppliedLater()
    {
        HookedLoader loader = new();
        loader.AfterLoad = call =>
        {
            if (call == 1)
            {
                // Unity rewrites the project file after the loader read it, before the workspace is built.
                AddDefine("Game.Core.csproj", "LATE_FLAG");
            }
        };
        ProjectSession session = await _fixture.LoadAsync(loader: loader);

        Solution solution = await session.GetSynchronizedSolutionAsync(["Game.Core.csproj"], Token);

        Assert.Contains("LATE_FLAG", GetDefines(solution, "Game.Core"));
    }

    [Fact]
    public async Task AMovedFolderKeepsItsAssemblyDefinition()
    {
        ProjectSession session = await _fixture.LoadAsync();
        Directory.Move(_fixture.GetPath("Assets/Game/Core"), _fixture.GetPath("Assets/Game/Core2"));

        Solution solution = await session.GetSynchronizedSolutionAsync(["Assets/Game/Core", "Assets/Game/Core2"], Token);

        Assert.Equal("Game.Core", Assert.Single(session.FindDocuments(solution, "Assets/Game/Core2/Stats.cs")).Project.Name);
        Assert.Equal(3, FixtureProject.GetProject(solution, "Game.Core").DocumentIds.Count);
        Assert.Empty(session.FindDocuments(solution, "Assets/Game/Core/Stats.cs"));
    }

    [Fact]
    public async Task AnEditorConfigChangedWithAProjectFileIsApplied()
    {
        ProjectSession session = await _fixture.LoadAsync();
        _fixture.WriteText(".editorconfig", _fixture.ReadText(".editorconfig").Replace("end_of_line = crlf", "end_of_line = lf", StringComparison.Ordinal));
        AddDefine("Game.Core.csproj", "EDITORCONFIG_FLAG");

        await session.GetSynchronizedSolutionAsync([".editorconfig", "Game.Core.csproj"], Token);

        Assert.Equal("lf", session.GetEditorConfigOptions("Assets/Scripts/Player.cs")["end_of_line"]);
    }

    [Fact]
    public async Task AnEditorConfigChangedBeforeLostEventsIsApplied()
    {
        ProjectSession session = await _fixture.LoadAsync();
        _fixture.WriteText(".editorconfig", _fixture.ReadText(".editorconfig").Replace("end_of_line = crlf", "end_of_line = lf", StringComparison.Ordinal));
        session.Watcher.MarkOverflow();

        await session.GetSynchronizedSolutionAsync(null, Token);

        Assert.Equal("lf", session.GetEditorConfigOptions("Assets/Scripts/Player.cs")["end_of_line"]);
    }

    [Fact]
    public async Task AReferencedAssemblyThatAppearsAfterTheLoadIsAdded()
    {
        string csproj = _fixture.ReadText("Game.Core.csproj").Replace(
            "<Reference Include=\"UnityEngine\">",
            "<Reference Include=\"Probe\"><HintPath>Library\\ScriptAssemblies\\Probe.dll</HintPath></Reference><Reference Include=\"UnityEngine\">",
            StringComparison.Ordinal);
        _fixture.WriteText("Game.Core.csproj", csproj);
        ProjectSession session = await _fixture.LoadAsync();
        string probe = _fixture.GetPath("Library/ScriptAssemblies/Probe.dll");
        Assert.Contains(probe, session.Model!.MissingReferences);

        Directory.CreateDirectory(Path.GetDirectoryName(probe)!);
        File.Copy(_fixture.GetPath("Library/UnityStubs/UnityEngine.dll"), probe);
        Solution solution = await session.GetSynchronizedSolutionAsync(["Library/ScriptAssemblies/Probe.dll"], Token);

        Assert.Contains(probe, session.Model!.FindProject("Game.Core")!.MetadataReferences);
        Assert.Contains(
            FixtureProject.GetProject(solution, "Game.Core").MetadataReferences.OfType<PortableExecutableReference>(),
            reference => string.Equals(reference.FilePath, probe, StringComparison.Ordinal));
    }

    [Fact]
    public async Task PathsOutsideTheScannedFoldersAreNotWalkedOrReloaded()
    {
        ProjectSession session = await _fixture.LoadAsync();
        _fixture.WriteText("Library/PackageCache/com.example.cached@1.0.0/Runtime/Cached.asmdef", "{ \"name\": \"Cached\" }");
        _fixture.WriteText("Library/Loose/Loose.cs", "public class Loose { }");
        ProjectModel model = session.Model!;
        Solution before = session.CurrentSolution;

        Solution after = await session.GetSynchronizedSolutionAsync(
            ["Library/PackageCache/com.example.cached@1.0.0/Runtime/Cached.asmdef", "Library", ".", "..", "/"],
            Token);

        Assert.Same(model, session.Model);
        Assert.Same(before, after);
    }

    private void AddDefine(string csprojPath, string define)
    {
        string csproj = _fixture.ReadText(csprojPath)
            .Replace("<DefineConstants>UNITY_6000_0_40;", $"<DefineConstants>{define};UNITY_6000_0_40;", StringComparison.Ordinal);
        _fixture.WriteText(csprojPath, csproj);
    }

    /// <summary>
    /// A loader whose second load (the first model reload of a sync) signals <paramref name="syncing"/> and waits for
    /// <paramref name="release"/>, so a test can send requests while a sync is in progress.
    /// </summary>
    private static HookedLoader BlockingSecondLoad(ManualResetEventSlim syncing, ManualResetEventSlim release) => new()
    {
        AfterLoad = call =>
        {
            if (call == 2)
            {
                syncing.Set();
                release.Wait(TimeSpan.FromSeconds(30));
            }
        },
    };

    private static IEnumerable<string> GetDefines(Solution solution, string projectName) =>
        ((CSharpParseOptions)FixtureProject.GetProject(solution, projectName).ParseOptions!).PreprocessorSymbolNames;

    /// <summary>The real loader with a hook after each load (numbered from 1); the hook may throw to fail that load.</summary>
    private sealed class HookedLoader : IProjectModelLoader
    {
        private readonly UnityProjectLoader _inner = new();
        private int _calls;

        public Action<int> AfterLoad { get; set; } = _ => { };

        public int Calls => _calls;

        public ProjectModel Load(string rootPath, UnilensConfiguration configuration, CancellationToken cancellationToken = default)
        {
            ProjectModel model = _inner.Load(rootPath, configuration, cancellationToken);
            AfterLoad(Interlocked.Increment(ref _calls));
            return model;
        }
    }
}
