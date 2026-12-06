using Unilens.Commands;
using Unilens.Daemon;
using Unilens.Projects;
using Unilens.Tests.Infrastructure;

namespace Unilens.Tests.Projects;

/// <summary>
/// A Unity project in a linked git worktree without project files of its own reads those of another working tree of the
/// repository, mapped to the worktree.
/// </summary>
public sealed class WorktreeProjectFilesTests
{
    [Fact]
    public void BorrowsTheMainCheckoutsProjectFilesMappedToTheWorktree()
    {
        using WorktreeFixture fixture = WorktreeFixture.Create();
        File.Delete(fixture.GetPath("Assets/Scripts/HealButton.cs"));
        fixture.WriteText("Assets/Scripts/WorktreeOnly.cs", "namespace Game { public class WorktreeOnly { } }");

        ProjectModel model = new UnityProjectLoader().Load(fixture.WorktreeRoot, UnilensConfiguration.Default, TestContext.Current.CancellationToken);

        Assert.Equal(fixture.Main.RootPath, Assert.IsType<BorrowedProjectFiles>(model.Borrowed).DonorRoot);
        Assert.Equal(fixture.Main.GetPath("BasicProject.sln"), model.SolutionPath);
        Assert.Equal([fixture.Main.RootPath], model.ProjectFileFolders);
        ProjectSpec scripts = model.FindProject("Assembly-CSharp")!;
        Assert.Equal(fixture.Main.GetPath("Assembly-CSharp.csproj"), scripts.CsprojPath);
        Assert.All(scripts.Documents, path => Assert.StartsWith(fixture.WorktreeRoot + Path.DirectorySeparatorChar, path, StringComparison.Ordinal));
        // A listed file the worktree lacks is left out; one only the worktree has is placed by Unity's rules.
        Assert.DoesNotContain(fixture.GetPath("Assets/Scripts/HealButton.cs"), scripts.Documents);
        Assert.Contains(fixture.GetPath("Assets/Scripts/WorktreeOnly.cs"), scripts.UnlistedDocuments);
        Assert.Contains(fixture.GetPath("Assets/Scripts/Player.cs"), scripts.Documents);
        Assert.Equal(fixture.GetPath("Assets/Game/Core/Stats.cs"), model.FindProject("Game.Core")!.Documents.Single(p => p.EndsWith("Stats.cs", StringComparison.Ordinal)));
    }

    [Fact]
    public void LibraryFilesComeFromTheWorktreeWhenItHasThemElseFromTheDonor()
    {
        using WorktreeFixture fixture = WorktreeFixture.Create();
        UnityProjectLoader loader = new();

        ProjectModel borrowed = loader.Load(fixture.WorktreeRoot, UnilensConfiguration.Default, TestContext.Current.CancellationToken);

        ProjectSpec tools = borrowed.FindProject("Example.Tools")!;
        Assert.Equal(ProjectKind.Package, tools.Kind);
        Assert.Equal(ProjectLoadMode.Assembly, tools.LoadMode);
        Assert.Equal(fixture.Main.GetPath("Library/ScriptAssemblies/Example.Tools.dll"), tools.AssemblyPath);
        Assert.Contains(fixture.Main.GetPath("Library/UnityStubs/UnityEngine.dll"), borrowed.FindProject("Assembly-CSharp")!.MetadataReferences);

        // The worktree's own Library (Unity opened it once, or it was cloned) wins file by file.
        Directory.CreateDirectory(fixture.GetPath("Library/UnityStubs"));
        File.Copy(fixture.Main.GetPath("Library/UnityStubs/UnityEngine.dll"), fixture.GetPath("Library/UnityStubs/UnityEngine.dll"));
        Directory.CreateDirectory(fixture.GetPath("Library/ScriptAssemblies"));
        File.Copy(fixture.Main.GetPath("Library/ScriptAssemblies/Example.Tools.dll"), fixture.GetPath("Library/ScriptAssemblies/Example.Tools.dll"));

        ProjectModel own = loader.Load(fixture.WorktreeRoot, UnilensConfiguration.Default, TestContext.Current.CancellationToken);

        Assert.Equal(fixture.GetPath("Library/ScriptAssemblies/Example.Tools.dll"), own.FindProject("Example.Tools")!.AssemblyPath);
        Assert.Contains(fixture.GetPath("Library/UnityStubs/UnityEngine.dll"), own.FindProject("Assembly-CSharp")!.MetadataReferences);
        Assert.Contains(fixture.Main.GetPath("Library/UnityStubs/UnityEditor.dll"), own.FindProject("Assembly-CSharp")!.MetadataReferences);
    }

    [Fact]
    public void MapsAbsolutePathsUnderTheDonorAndKeepsOthers()
    {
        using WorktreeFixture fixture = WorktreeFixture.Create();
        using TempFolder outside = TempFolder.Create();
        string shared = Path.Combine(outside.RootPath, "Shared.dll");
        File.Copy(fixture.Main.GetPath("Library/UnityStubs/UnityEngine.dll"), shared);
        // Unity writes absolute paths for references; a local package outside the repository stays where it is.
        string csproj = fixture.Main.ReadText("Assembly-CSharp.csproj")
            .Replace("Include=\"Assets\\", $"Include=\"{fixture.Main.RootPath}/Assets/", StringComparison.Ordinal)
            .Replace("<HintPath>Library\\UnityStubs\\UnityEditor.dll", $"<HintPath>{fixture.Main.RootPath}/Library/UnityStubs/UnityEditor.dll", StringComparison.Ordinal)
            .Replace("<Reference Include=\"UnityEngine\">", $"<Reference Include=\"Shared\"><HintPath>{shared}</HintPath></Reference><Reference Include=\"UnityEngine\">", StringComparison.Ordinal);
        fixture.Main.WriteText("Assembly-CSharp.csproj", csproj);

        ProjectSpec scripts = new UnityProjectLoader().Load(fixture.WorktreeRoot, UnilensConfiguration.Default, TestContext.Current.CancellationToken).FindProject("Assembly-CSharp")!;

        Assert.Contains(fixture.GetPath("Assets/Scripts/Player.cs"), scripts.Documents);
        Assert.DoesNotContain(scripts.Documents, path => path.StartsWith(fixture.Main.RootPath + Path.DirectorySeparatorChar, StringComparison.Ordinal));
        Assert.Contains(shared, scripts.MetadataReferences);
        Assert.Contains(fixture.Main.GetPath("Library/UnityStubs/UnityEditor.dll"), scripts.MetadataReferences);
    }

    [Fact]
    public void ReferencesTheWorktreeLacksComeFromTheDonorButSourcesNever()
    {
        using WorktreeFixture fixture = WorktreeFixture.Create();
        File.Copy(fixture.Main.GetPath("Library/UnityStubs/UnityEngine.dll"), fixture.Main.GetPath("Assets/Plugins/Vendor.dll"));
        string csproj = fixture.Main.ReadText("Assembly-CSharp.csproj")
            .Replace("<Reference Include=\"UnityEngine\">", "<Reference Include=\"Vendor\"><HintPath>Assets\\Plugins\\Vendor.dll</HintPath></Reference><Reference Include=\"UnityEngine\">", StringComparison.Ordinal);
        fixture.Main.WriteText("Assembly-CSharp.csproj", csproj);
        fixture.Main.WriteText("Assets/Scripts/MainOnly.cs", "namespace Game { public class MainOnly { } }");
        fixture.Main.WriteText("Assembly-CSharp.csproj", fixture.Main.ReadText("Assembly-CSharp.csproj")
            .Replace("<Compile Include=\"Assets\\Scripts\\Player.cs\" />", "<Compile Include=\"Assets\\Scripts\\Player.cs\" /><Compile Include=\"Assets\\Scripts\\MainOnly.cs\" />", StringComparison.Ordinal));

        ProjectSpec scripts = new UnityProjectLoader().Load(fixture.WorktreeRoot, UnilensConfiguration.Default, TestContext.Current.CancellationToken).FindProject("Assembly-CSharp")!;

        Assert.Contains(fixture.Main.GetPath("Assets/Plugins/Vendor.dll"), scripts.MetadataReferences);
        Assert.DoesNotContain(scripts.Documents, path => path.EndsWith("MainOnly.cs", StringComparison.Ordinal));
    }

    [Fact]
    public void PlacesTheProjectOfANestedUnityRoot()
    {
        using TempFolder temp = TempFolder.Create();
        using FixtureProject source = FixtureProject.Create();
        string repository = PathUtilities.ResolveLinks(temp.Folder("repo"));
        string worktree = PathUtilities.ResolveLinks(temp.Folder("wt"));
        GitLayout.CopyDirectory(source.RootPath, Path.Combine(repository, "Client"));
        string git = GitLayout.InitMain(repository);
        GitLayout.AddWorktree(git, "wt", worktree);
        GitLayout.CopyCheckout(Path.Combine(repository, "Client"), Path.Combine(worktree, "Client"));

        ProjectModel model = new UnityProjectLoader().Load(Path.Combine(worktree, "Client"), UnilensConfiguration.Default, TestContext.Current.CancellationToken);

        Assert.Equal(Path.Combine(repository, "Client"), model.Borrowed?.DonorRoot);
        Assert.Contains(Path.Combine(worktree, "Client", "Assets", "Scripts", "Player.cs"), model.FindProject("Assembly-CSharp")!.Documents);
        Assert.Equal(ProjectLoadMode.Assembly, model.FindProject("Example.Tools")!.LoadMode);
    }

    [Fact]
    public void ABareRepositoryBorrowsFromAnotherWorktree()
    {
        using TempFolder temp = TempFolder.Create();
        using FixtureProject source = FixtureProject.Create();
        string bare = GitLayout.InitBare(PathUtilities.ResolveLinks(temp.Folder("repo.git")));
        string withFiles = PathUtilities.ResolveLinks(Path.Combine(temp.RootPath, "a"));
        string withoutFiles = PathUtilities.ResolveLinks(Path.Combine(temp.RootPath, "b"));
        GitLayout.CopyDirectory(source.RootPath, withFiles);
        GitLayout.AddWorktree(bare, "a", withFiles);
        GitLayout.CopyCheckout(withFiles, withoutFiles);
        GitLayout.AddWorktree(bare, "b", withoutFiles, relativePaths: true);

        ProjectModel model = new UnityProjectLoader().Load(withoutFiles, UnilensConfiguration.Default, TestContext.Current.CancellationToken);

        Assert.Equal(withFiles, model.Borrowed?.DonorRoot);
        Assert.Contains(Path.Combine(withoutFiles, "Assets", "Scripts", "Player.cs"), model.FindProject("Assembly-CSharp")!.Documents);
    }

    [Fact]
    public void AMainCheckoutWithoutFilesLeavesAnotherWorktreeAsTheDonor()
    {
        using WorktreeFixture fixture = WorktreeFixture.Create();
        string other = Path.Combine(Path.GetDirectoryName(fixture.WorktreeRoot)!, "other");
        GitLayout.CopyCheckout(fixture.Main.RootPath, other);
        GitLayout.CopyProjectFiles(fixture.Main.RootPath, other);
        GitLayout.AddWorktree(fixture.GitDirectory, "other", other);
        GitLayout.DeleteProjectFiles(fixture.Main.RootPath);

        ProjectModel model = new UnityProjectLoader().Load(fixture.WorktreeRoot, UnilensConfiguration.Default, TestContext.Current.CancellationToken);

        Assert.Equal(other, model.Borrowed?.DonorRoot);
        Assert.Contains(fixture.GetPath("Assets/Scripts/Player.cs"), model.FindProject("Assembly-CSharp")!.Documents);
    }

    [Fact]
    public void WithNothingToBorrowWatchesEveryOtherWorkingTree()
    {
        using WorktreeFixture fixture = WorktreeFixture.Create();
        GitLayout.DeleteProjectFiles(fixture.Main.RootPath);

        ProjectModel model = new UnityProjectLoader().Load(fixture.WorktreeRoot, UnilensConfiguration.Default, TestContext.Current.CancellationToken);

        Assert.Null(model.Borrowed);
        Assert.Empty(model.Projects);
        Assert.Equal([fixture.Main.RootPath], model.ProjectFileFolders);
    }

    [Fact]
    public void TheMainCheckoutNeverBorrows()
    {
        using WorktreeFixture fixture = WorktreeFixture.Create();
        GitLayout.CopyProjectFiles(fixture.Main.RootPath, fixture.WorktreeRoot);
        GitLayout.DeleteProjectFiles(fixture.Main.RootPath);

        ProjectModel model = new UnityProjectLoader().Load(fixture.Main.RootPath, UnilensConfiguration.Default, TestContext.Current.CancellationToken);

        Assert.Null(model.Borrowed);
        Assert.Empty(model.ProjectFileFolders);
        Assert.Empty(model.Projects);
    }

    [Fact]
    public void LeavesOutPackagesTheWorktreeDoesNotUseAndNamesOtherVersions()
    {
        using WorktreeFixture fixture = WorktreeFixture.Create();
        // A file the package adds to an assembly of Assets/ through an assembly reference file.
        string extension = fixture.Main.WriteText("Library/PackageCache/com.example.tools@1.0.0/Runtime/CoreExtension.cs", "namespace Example.Tools { }");
        string coreProject = File.ReadAllText(fixture.Main.GetPath("Game.Core.csproj"));
        fixture.Main.WriteText("Game.Core.csproj", coreProject.Replace(
            """<Compile Include="Assets\Game\Core\Stats.cs" />""",
            """<Compile Include="Assets\Game\Core\Stats.cs" /><Compile Include="Library\PackageCache\com.example.tools@1.0.0\Runtime\CoreExtension.cs" />""",
            StringComparison.Ordinal));
        fixture.WriteText("Packages/packages-lock.json", """{ "dependencies": { "com.example.other": { "version": "1.0.0" } } }""");

        ProjectModel model = new UnityProjectLoader().Load(fixture.WorktreeRoot, UnilensConfiguration.Default, TestContext.Current.CancellationToken);

        Assert.Null(model.FindProject("Example.Tools"));
        Assert.Contains(model.SkippedProjects, s => s.Name == "Example.Tools" && s.Reason.Contains("packages-lock.json", StringComparison.Ordinal));
        Assert.DoesNotContain(extension, model.FindProject("Game.Core")!.Documents);
        Assert.Contains(fixture.GetPath("Assets/Game/Core/Stats.cs"), model.FindProject("Game.Core")!.Documents);

        fixture.WriteText("Packages/packages-lock.json", """{ "dependencies": { "com.example.tools": { "version": "https://example.com/tools.git", "source": "git", "hash": "abcdef0123456789" } } }""");
        fixture.Main.WriteText("Packages/packages-lock.json", """{ "dependencies": { "com.example.tools": { "version": "https://example.com/tools.git", "source": "git", "hash": "abcdef0123456789" } } }""");
        model = new UnityProjectLoader().Load(fixture.WorktreeRoot, UnilensConfiguration.Default, TestContext.Current.CancellationToken);

        Assert.NotNull(model.FindProject("Example.Tools"));
        Assert.Contains(extension, model.FindProject("Game.Core")!.Documents);
        Assert.Empty(model.Borrowed!.PackageMismatches);

        fixture.Main.WriteText("Packages/packages-lock.json", """{ "dependencies": { "com.example.tools": { "version": "https://example.com/tools.git", "source": "git", "hash": "1234567890abcdef" } } }""");
        model = new UnityProjectLoader().Load(fixture.WorktreeRoot, UnilensConfiguration.Default, TestContext.Current.CancellationToken);

        Assert.NotNull(model.FindProject("Example.Tools"));
        Assert.Equal(["com.example.tools"], model.Borrowed!.PackageMismatches);
    }

    [Fact]
    public void FindsTheWorkingTreesOfARepositoryFromGitsFiles()
    {
        using WorktreeFixture fixture = WorktreeFixture.Create(nested: true);
        using TempFolder temp = TempFolder.Create();
        // An administrative name unlike the folder's, a worktree whose folder is gone, and a submodule-like .git file.
        string renamed = PathUtilities.ResolveLinks(temp.Folder("elsewhere/Game"));
        GitLayout.AddWorktree(fixture.GitDirectory, "Game1", renamed, relativePaths: true);
        GitLayout.AddWorktree(fixture.GitDirectory, "gone", Path.Combine(temp.RootPath, "gone"));
        Directory.Delete(Path.Combine(temp.RootPath, "gone"), recursive: true);
        string submodule = temp.Folder("module");
        Directory.CreateDirectory(Path.Combine(fixture.GitDirectory, "modules", "module"));
        File.WriteAllText(Path.Combine(submodule, ".git"), $"gitdir: {Path.Combine(fixture.GitDirectory, "modules", "module")}\n");

        GitCheckout checkout = Assert.IsType<GitCheckout>(GitWorktrees.FindCheckout(fixture.GetPath("Assets/Scripts/Player.cs")));
        IReadOnlyList<GitWorkingTree> others = GitWorktrees.FindOtherWorkingTrees(checkout);

        Assert.True(checkout.IsLinkedWorktree);
        Assert.Equal(fixture.WorktreeRoot, checkout.Top);
        Assert.Equal([new GitWorkingTree(fixture.Main.RootPath, IsMain: true), new GitWorkingTree(renamed, IsMain: false)], others);
        Assert.False(GitWorktrees.FindCheckout(submodule)!.IsLinkedWorktree);
        Assert.False(GitWorktrees.FindCheckout(fixture.Main.RootPath)!.IsLinkedWorktree);
        Assert.True(GitWorktrees.IsInOtherWorktreeOfSameRepository(renamed, fixture.Main.RootPath));
        Assert.False(GitWorktrees.IsInOtherWorktreeOfSameRepository(fixture.Main.RootPath, renamed));
    }

    [Fact]
    public void TheInstructionsAreTheNormalOnesWhileProjectFilesCanBeBorrowed()
    {
        using WorktreeFixture fixture = WorktreeFixture.Create();

        Assert.Equal(ProjectInstructions.Build(fixture.WorktreeRoot), ProjectInstructions.For(fixture.WorktreeRoot));

        GitLayout.DeleteProjectFiles(fixture.Main.RootPath);
        string instructions = ProjectInstructions.For(fixture.WorktreeRoot);
        Assert.Equal(ProjectInstructions.BuildWithoutProjectFiles(fixture.WorktreeRoot, inWorktreeWithOthers: true), instructions);
        Assert.Contains("nor in any other working tree", instructions, StringComparison.Ordinal);
        Assert.Contains("here or in another working tree", instructions, StringComparison.Ordinal);
    }

    [Fact]
    public void ASessionInAWorktreeServesTheWorktreeEvenWhenClaudeCodeNamesTheMainCheckout()
    {
        using WorktreeFixture fixture = WorktreeFixture.Create(nested: true);
        using WorktreeFixture separate = WorktreeFixture.Create();

        Assert.Equal(fixture.WorktreeRoot, McpCommand.DiscoverProject(fixture.Main.RootPath, fixture.GetPath("Assets/Scripts")).Root);
        Assert.Equal(separate.WorktreeRoot, McpCommand.DiscoverProject(separate.Main.RootPath, separate.WorktreeRoot).Root);
        // The main checkout as the current folder keeps the session's folder.
        Assert.Equal(fixture.WorktreeRoot, McpCommand.DiscoverProject(fixture.WorktreeRoot, fixture.Main.RootPath).Root);
        Assert.Equal(fixture.Main.RootPath, McpCommand.DiscoverProject(fixture.Main.RootPath, fixture.Main.RootPath).Root);
    }

    [Fact]
    public void FilesOfACheckoutNestedInTheProjectAreNotTheProjects()
    {
        using WorktreeFixture fixture = WorktreeFixture.Create(nested: true);
        // A sparse worktree with scripts but no ProjectSettings: not a Unity project of its own.
        string sparse = Path.Combine(fixture.Main.RootPath, ".claude", "worktrees", "sparse");
        GitLayout.AddWorktree(fixture.GitDirectory, "sparse", sparse);
        Directory.CreateDirectory(Path.Combine(sparse, "Assets", "Editor"));
        File.WriteAllText(Path.Combine(sparse, "Assets", "Editor", "Build.cs"), "class Build { }");
        string tools = Path.Combine(fixture.Main.RootPath, "Tools", "checkout");
        Directory.CreateDirectory(Path.Combine(tools, "src"));
        GitLayout.AddWorktree(fixture.GitDirectory, "tools", tools);

        Assert.Null(ProjectRootLocator.Find(Path.Combine(sparse, "Assets", "Editor", "Build.cs")));
        Assert.Null(ProjectRootLocator.Find(sparse));
        Assert.Null(ProjectRootLocator.Find(Path.Combine(tools, "src")));
        Assert.Null(ProjectRootLocator.Find(Path.Combine(fixture.Main.RootPath, ".claude")));
        Assert.Null(ProjectRootLocator.Find(fixture.Main.GetPath("Assets/Hidden~/Script.cs")));
        Assert.Equal(fixture.WorktreeRoot, ProjectRootLocator.Find(fixture.GetPath("Assets/Scripts/Player.cs")));
        Assert.Equal(fixture.Main.RootPath, ProjectRootLocator.Find(fixture.Main.GetPath("Assets/Scripts/Player.cs")));
        Assert.Equal(fixture.Main.RootPath, ProjectRootLocator.Find(fixture.Main.GetPath("Tools/Other/Script.cs")));
    }

    [Fact]
    public void AWorktreeOfAnotherRepositoryInTheProjectIsPartOfIt()
    {
        using WorktreeFixture fixture = WorktreeFixture.Create(nested: true);
        using TempFolder library = TempFolder.Create();
        // A package developer tests a branch of the package in the game: git -C <package repository> worktree add
        // <game>/Packages/com.example.local. The game's project files compile its scripts.
        string libraryGit = GitLayout.InitMain(library.RootPath);
        string package = fixture.Main.GetPath("Packages/com.example.local");
        GitLayout.AddWorktree(libraryGit, "local", package);
        string script = Path.Combine(package, "Runtime", "LocalThing.cs");
        Directory.CreateDirectory(Path.GetDirectoryName(script)!);
        File.WriteAllText(script, "namespace Local { public class LocalThing { } }");
        // The same in the worktree of the game, and a worktree of the game's own repository in its Packages/.
        string worktreePackage = fixture.GetPath("Packages/com.example.local");
        GitLayout.AddWorktree(libraryGit, "local-worktree", worktreePackage);
        string ownCheckout = fixture.Main.GetPath("Packages/com.example.own");
        Directory.CreateDirectory(Path.Combine(ownCheckout, "Runtime"));
        GitLayout.AddWorktree(fixture.GitDirectory, "own", ownCheckout);

        Assert.Equal(fixture.Main.RootPath, ProjectRootLocator.Find(script));
        Assert.Equal(fixture.Main.RootPath, ProjectRootLocator.Find(package));
        Assert.Equal(fixture.Main.RootPath, ProjectRootLocator.Discover(package).Root);
        Assert.Equal(fixture.WorktreeRoot, ProjectRootLocator.Find(Path.Combine(worktreePackage, "Runtime", "LocalThing.cs")));
        Assert.Null(ProjectRootLocator.Find(Path.Combine(ownCheckout, "Runtime")));
    }
}
