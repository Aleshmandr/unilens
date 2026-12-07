using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Text;
using Unilens.Projects;
using Unilens.Tests.Infrastructure;
using Unilens.Workspace;

namespace Unilens.Tests.Workspace;

/// <summary>A session in a git worktree without project files of its own, which borrows those of the main checkout.</summary>
public sealed class WorktreeSessionTests : IDisposable
{
    private readonly WorktreeFixture _fixture = WorktreeFixture.Create();

    public void Dispose() => _fixture.Dispose();

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task LoadsTheWorktreesCodeWithoutCompilerErrors()
    {
        ProjectSession session = await _fixture.LoadAsync();
        Solution solution = session.CurrentSolution;

        Assert.Equal(_fixture.Main.RootPath, session.BorrowedFrom);
        Assert.Null(session.DescribeMissingCode());
        Assert.Equal(
            ["Assembly-CSharp", "Assembly-CSharp-Editor", "Assembly-CSharp-Editor-firstpass", "Assembly-CSharp-firstpass", "Game.Core"],
            solution.Projects.Select(p => p.Name).Order(StringComparer.Ordinal));
        foreach (Project project in solution.Projects)
        {
            Assert.Empty(await FixtureProject.GetErrorsAsync(project));
            Assert.All(project.Documents, d => Assert.StartsWith(_fixture.WorktreeRoot + Path.DirectorySeparatorChar, d.FilePath, StringComparison.Ordinal));
        }

        Document player = Assert.Single(session.FindDocuments(solution, "Assets/Scripts/Player.cs"));
        Assert.Equal(_fixture.GetPath("Assets/Scripts/Player.cs"), player.FilePath);
        Assert.Equal(_fixture.Main.GetPath("Library/PackageCache"), session.PackageCachePath);
    }

    [Fact]
    public async Task WritesTheWorktreeAndNeverTheMainCheckout()
    {
        string mainText = _fixture.Main.ReadText("Assets/Scripts/Spawner.cs");
        ProjectSession session = await _fixture.LoadAsync();

        ApplyChangesResult result = await ChangeTextAsync(session, _fixture.GetPath("Assets/Scripts/Spawner.cs"), "namespace Game { public class Spawner { public int Worktree; } }");

        Assert.True(result.Succeeded, result.Message);
        Assert.Equal([_fixture.GetPath("Assets/Scripts/Spawner.cs")], result.WrittenFiles);
        Assert.Contains("Worktree", File.ReadAllText(_fixture.GetPath("Assets/Scripts/Spawner.cs")), StringComparison.Ordinal);
        Assert.Equal(mainText, _fixture.Main.ReadText("Assets/Scripts/Spawner.cs"));
    }

    [Fact]
    public async Task RefusesAChangeToADocumentOutsideTheWorktree()
    {
        // A local package outside the repository: the borrowed project file names it, and its path stays.
        using TempFolder outside = TempFolder.Create();
        string shared = Path.Combine(PathUtilities.ResolveLinks(outside.RootPath), "Shared", "SharedCode.cs");
        Directory.CreateDirectory(Path.GetDirectoryName(shared)!);
        File.WriteAllText(shared, "namespace Shared { public class SharedCode { } }");
        _fixture.Main.WriteText("Assembly-CSharp.csproj", _fixture.Main.ReadText("Assembly-CSharp.csproj").Replace(
            "<Compile Include=\"Assets\\Scripts\\Player.cs\" />",
            $"<Compile Include=\"Assets\\Scripts\\Player.cs\" /><Compile Include=\"{shared}\" />",
            StringComparison.Ordinal));
        ProjectSession session = await _fixture.LoadAsync();
        Solution solution = await session.GetSynchronizedSolutionAsync([shared, "Assets/Scripts/Player.cs"], Token);
        Document sharedDocument = Assert.Single(session.FindDocuments(solution, shared));
        Document player = Assert.Single(session.FindDocuments(solution, "Assets/Scripts/Player.cs"));
        Solution changed = sharedDocument.WithText(SourceText.From("namespace Shared { public class Changed { } }")).Project.Solution;
        changed = changed.WithDocumentText(player.Id, SourceText.From("namespace Game { public class Player { } }"));

        ApplyChangesResult result = await session.ApplyChangesAsync(changed, null, Token);

        Assert.False(result.Succeeded);
        Assert.Contains("outside the project root", result.Message, StringComparison.Ordinal);
        Assert.Contains("SharedCode", File.ReadAllText(shared), StringComparison.Ordinal);
        Assert.DoesNotContain("public class Player { }", File.ReadAllText(_fixture.GetPath("Assets/Scripts/Player.cs")), StringComparison.Ordinal);
        Assert.Same(solution, session.CurrentSolution);
    }

    [Fact]
    public async Task RefusesAWriteThroughALinkIntoTheMainCheckout()
    {
        _fixture.Main.WriteText("Assets/Linked/Linked.cs", "namespace Game { public class Linked { } }");
        FileLinks.CreateDirectoryLink(_fixture.GetPath("Assets/Linked"), _fixture.Main.GetPath("Assets/Linked"));
        ProjectSession session = await _fixture.LoadAsync();

        ApplyChangesResult result = await ChangeTextAsync(session, _fixture.GetPath("Assets/Linked/Linked.cs"), "namespace Game { public class Changed { } }");

        Assert.False(result.Succeeded);
        Assert.Contains("outside the project root", result.Message, StringComparison.Ordinal);
        Assert.Contains("class Linked", _fixture.Main.ReadText("Assets/Linked/Linked.cs"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task NeverWritesIntoADonorNestedInTheWorktree()
    {
        // Another worktree made inside this one, the only working tree Unity has opened: the donor.
        string donor = Path.Combine(_fixture.WorktreeRoot, ".claude", "worktrees", "donor");
        GitLayout.CopyCheckout(_fixture.Main.RootPath, donor);
        GitLayout.CopyProjectFiles(_fixture.Main.RootPath, donor);
        GitLayout.CopyDirectory(_fixture.Main.GetPath("Library"), Path.Combine(donor, "Library"));
        GitLayout.AddWorktree(_fixture.GitDirectory, "donor", donor);
        GitLayout.DeleteProjectFiles(_fixture.Main.RootPath);
        // A source project compiles a file of the donor's Library/, as an .asmref into a cached package makes it do.
        string helper = Path.Combine(donor, "Library", "PackageCache", "com.example.tools@1.0.0", "Runtime", "PackageHelper.cs");
        File.WriteAllText(helper, "namespace Game.Core { public class PackageHelper { } }");
        string csproj = Path.Combine(donor, "Game.Core.csproj");
        File.WriteAllText(csproj, File.ReadAllText(csproj).Replace(
            "<Compile Include=\"Assets\\Game\\Core\\Stats.cs\" />",
            "<Compile Include=\"Assets\\Game\\Core\\Stats.cs\" /><Compile Include=\"Library\\PackageCache\\com.example.tools@1.0.0\\Runtime\\PackageHelper.cs\" />",
            StringComparison.Ordinal));
        ProjectSession session = await _fixture.LoadAsync();
        Assert.Equal(donor, session.BorrowedFrom);
        Assert.Equal("Game.Core", Assert.Single(session.FindDocuments(session.CurrentSolution, helper)).Project.Name);

        ApplyChangesResult result = await ChangeTextAsync(session, helper, "namespace Game.Core { public class PackageHelper2 { } }");
        ApplyChangesResult move = await session.ApplyChangesAsync(
            session.CurrentSolution,
            [FileOperation.Move("Assets/Scripts/Spawner.cs", Path.Combine(donor, "Assets", "Scripts", "Moved.cs"))],
            Token);

        Assert.False(result.Succeeded);
        Assert.Contains("another working tree of the repository", result.Message, StringComparison.Ordinal);
        Assert.Contains("class PackageHelper { }", File.ReadAllText(helper), StringComparison.Ordinal);
        Assert.False(move.Succeeded);
        Assert.True(File.Exists(_fixture.GetPath("Assets/Scripts/Spawner.cs")));
        Assert.False(File.Exists(Path.Combine(donor, "Assets", "Scripts", "Moved.cs")));
        // The worktree's own files are still written.
        Assert.True((await ChangeTextAsync(session, _fixture.GetPath("Assets/Scripts/Spawner.cs"), "namespace Game { public class Spawner { public int Own; } }")).Succeeded);
    }

    [Fact]
    public async Task RefusesToMoveAFileOutOfTheWorktree()
    {
        ProjectSession session = await _fixture.LoadAsync();
        string target = _fixture.Main.GetPath("Assets/Scripts/Moved.cs");

        ApplyChangesResult result = await session.ApplyChangesAsync(
            session.CurrentSolution,
            [FileOperation.Move("Assets/Scripts/Spawner.cs", target)],
            Token);

        Assert.False(result.Succeeded);
        Assert.True(File.Exists(_fixture.GetPath("Assets/Scripts/Spawner.cs")));
        Assert.False(File.Exists(target));
    }

    [Fact]
    public async Task ReloadsWhenUnityRegeneratesTheDonorsProjectFiles()
    {
        ProjectSession session = await _fixture.LoadAsync();
        AddDefine(_fixture.Main.GetPath("Game.Core.csproj"), "DONOR_FLAG");
        session.Watcher.MarkDirty(_fixture.Main.GetPath("Game.Core.csproj"));

        Solution solution = await session.GetSynchronizedSolutionAsync(null, Token);

        Assert.Contains("DONOR_FLAG", GetDefines(solution, "Game.Core"));
        Assert.All(FixtureProject.GetProject(solution, "Game.Core").Documents, d => Assert.StartsWith(_fixture.WorktreeRoot, d.FilePath, StringComparison.Ordinal));
    }

    [Fact(Timeout = TestTimeouts.Watcher)]
    public async Task TheWatcherFollowsTheDonorsProjectFiles()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        ProjectSession session = await _fixture.LoadAsync(watchFiles: true);
        // The first sync settles the check of the donor's files that the load queued.
        await session.GetSynchronizedSolutionAsync(null, cancellationToken);
        AddDefine(_fixture.Main.GetPath("Game.Core.csproj"), "WATCHED_FLAG");

        DateTime deadline = DateTime.UtcNow.AddSeconds(20);
        Solution solution = session.CurrentSolution;
        while (!GetDefines(solution, "Game.Core").Contains("WATCHED_FLAG") && DateTime.UtcNow < deadline)
        {
            await Task.Delay(100, cancellationToken);
            solution = await session.GetSynchronizedSolutionAsync(null, cancellationToken);
        }

        Assert.Contains("WATCHED_FLAG", GetDefines(solution, "Game.Core"));
    }

    [Fact]
    public async Task SwitchesToTheWorktreesOwnProjectFilesWhenUnityWritesThem()
    {
        ProjectSession session = await _fixture.LoadAsync();
        GitLayout.CopyProjectFiles(_fixture.Main.RootPath, _fixture.WorktreeRoot);
        AddDefine(_fixture.GetPath("Game.Core.csproj"), "OWN_FLAG");

        Solution solution = await session.GetSynchronizedSolutionAsync(["BasicProject.sln"], Token);

        Assert.Null(session.BorrowedFrom);
        Assert.Equal(_fixture.GetPath("BasicProject.sln"), session.Model!.SolutionPath);
        Assert.Empty(session.Model.ProjectFileFolders);
        Assert.Contains("OWN_FLAG", GetDefines(solution, "Game.Core"));
        Assert.Single(session.FindDocuments(solution, "Assets/Scripts/Player.cs"));

        // The main checkout's project files no longer matter.
        AddDefine(_fixture.Main.GetPath("Game.Core.csproj"), "DONOR_FLAG");
        session.Watcher.MarkDirty(_fixture.Main.GetPath("Game.Core.csproj"));
        ProjectModel model = session.Model;
        await session.GetSynchronizedSolutionAsync(null, Token);
        Assert.Same(model, session.Model);
    }

    [Fact]
    public async Task SaysNoCodeIsLoadedWhileNoWorkingTreeHasProjectFilesThenBorrowsThem()
    {
        string backup = Path.Combine(_fixture.Main.RootPath, "Library", "ProjectFilesBackup");
        Directory.CreateDirectory(backup);
        GitLayout.CopyProjectFiles(_fixture.Main.RootPath, backup);
        GitLayout.DeleteProjectFiles(_fixture.Main.RootPath);
        ProjectSession session = await _fixture.LoadAsync();

        string missing = Assert.IsType<string>(session.DescribeMissingCode());
        Assert.Contains("nor in any other working tree", missing, StringComparison.Ordinal);
        Assert.Equal([_fixture.Main.RootPath], session.Model!.ProjectFileFolders);

        // Unity opens the main checkout and writes its project files.
        GitLayout.CopyProjectFiles(backup, _fixture.Main.RootPath);
        session.Watcher.MarkDirty(_fixture.Main.GetPath("BasicProject.sln"));
        Solution solution = await session.GetSynchronizedSolutionAsync(null, Token);

        Assert.Equal(_fixture.Main.RootPath, session.BorrowedFrom);
        Assert.Null(session.DescribeMissingCode());
        Assert.Single(session.FindDocuments(solution, "Assets/Scripts/Player.cs"));
    }

    [Fact]
    public async Task AnAssemblyCompiledInTheWorktreeReplacesTheDonors()
    {
        ProjectSession session = await _fixture.LoadAsync();
        Assert.Equal(_fixture.Main.GetPath("Library/ScriptAssemblies/Example.Tools.dll"), session.Model!.FindProject("Example.Tools")!.AssemblyPath);
        Directory.CreateDirectory(_fixture.GetPath("Library/ScriptAssemblies"));
        File.Copy(_fixture.Main.GetPath("Library/ScriptAssemblies/Example.Tools.dll"), _fixture.GetPath("Library/ScriptAssemblies/Example.Tools.dll"));

        await session.GetSynchronizedSolutionAsync(["Library/ScriptAssemblies/Example.Tools.dll"], Token);

        Assert.Equal(_fixture.GetPath("Library/ScriptAssemblies/Example.Tools.dll"), session.Model!.FindProject("Example.Tools")!.AssemblyPath);
    }

    [Fact]
    public async Task TheMainCheckoutsSessionIgnoresWorktreesNestedInIt()
    {
        using WorktreeFixture nested = WorktreeFixture.Create(nested: true);
        nested.WriteText("Assets/Scripts/OnlyInTheWorktree.cs", "namespace Game { public class OnlyInTheWorktree { } }");
        nested.WriteText("Assets/Scripts/OnlyInTheWorktree.cs.meta", "fileFormatVersion: 2\nguid: 0f1e2d3c4b5a69788796a5b4c3d2e1f0\n");
        GitLayout.CopyProjectFiles(nested.Main.RootPath, nested.WorktreeRoot);
        ProjectSession session = await nested.Main.LoadAsync(watchFiles: true);
        string worktrees = Path.Combine(nested.Main.RootPath, ".claude");

        session.Watcher.MarkOverflow();
        Solution solution = await session.GetSynchronizedSolutionAsync(
            [nested.GetPath("Assets/Scripts/OnlyInTheWorktree.cs"), nested.GetPath("Assets/Scripts"), nested.GetPath("BasicProject.sln"), nested.WorktreeRoot],
            Token);

        Assert.Null(session.BorrowedFrom);
        Assert.Empty(session.Model!.ProjectFileFolders);
        Assert.DoesNotContain(solution.Projects.SelectMany(p => p.Documents), d => d.FilePath!.StartsWith(worktrees, StringComparison.Ordinal));
        Assert.Empty(session.FindDocuments(solution, nested.GetPath("Assets/Scripts/OnlyInTheWorktree.cs")));
        Assert.Single(session.FindDocuments(solution, "Assets/Scripts/Player.cs"));
    }

    private static async Task<ApplyChangesResult> ChangeTextAsync(ProjectSession session, string path, string text)
    {
        Solution solution = await session.GetSynchronizedSolutionAsync([path], Token);
        Document document = Assert.Single(session.FindDocuments(solution, path));
        return await session.ApplyChangesAsync(document.WithText(SourceText.From(text)).Project.Solution, null, Token);
    }

    private static void AddDefine(string csprojPath, string define)
    {
        string csproj = File.ReadAllText(csprojPath)
            .Replace("<DefineConstants>UNITY_6000_0_40;", $"<DefineConstants>{define};UNITY_6000_0_40;", StringComparison.Ordinal);
        DateTime previous = File.GetLastWriteTimeUtc(csprojPath);
        File.WriteAllText(csprojPath, csproj);
        if (File.GetLastWriteTimeUtc(csprojPath) <= previous)
        {
            File.SetLastWriteTimeUtc(csprojPath, previous.AddSeconds(2));
        }
    }

    private static IEnumerable<string> GetDefines(Solution solution, string projectName) =>
        ((CSharpParseOptions)FixtureProject.GetProject(solution, projectName).ParseOptions!).PreprocessorSymbolNames;
}
