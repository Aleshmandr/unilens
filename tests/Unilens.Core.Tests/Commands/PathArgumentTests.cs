using Unilens.Commands;
using Unilens.Tests.Infrastructure;

namespace Unilens.Tests.Commands;

/// <summary>The paths the command line reads: <c>--project</c>, the session folder and the file of an edit.</summary>
public sealed class PathArgumentTests
{
    [Fact]
    public void FindsTheProjectOfAProjectArgument()
    {
        using TempFolder temp = TempFolder.Create();
        string root = temp.UnityProject("Game");

        Assert.Equal(root, CommandProject.Resolve(root, "use --project"));
        Assert.Equal(root, CommandProject.Resolve(Path.Combine(root, "Assets") + Path.DirectorySeparatorChar, "use --project"));
        if (OperatingSystem.IsWindows())
        {
            Assert.Equal(root, CommandProject.Resolve(ShellPaths.GitBash(root), "use --project"));
            Assert.Equal(root, CommandProject.Resolve(ShellPaths.Wsl(root), "use --project"));
            Assert.Equal(root, CommandProject.Resolve(root.Replace('\\', '/'), "use --project"));
        }
    }

    [Fact]
    public void RejectsAnEmptyProjectArgument()
    {
        // Not the current folder's project: an empty --project is most likely an unset variable.
        Assert.Null(CommandProject.Resolve(string.Empty, "use --project"));
    }

    [Fact]
    public async Task RejectsAnEmptyProjectArgumentOfTheDaemon()
    {
        Assert.Equal(2, await DaemonCommand.RunAsync(string.Empty, TestContext.Current.CancellationToken));
    }

    [Fact]
    public void ReadsAGitBashSessionFolderOnWindows()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Git Bash spells Windows drive paths.");
        using TempFolder temp = TempFolder.Create();
        string session = temp.UnityProject("Session");
        string current = temp.UnityProject("Current");

        Assert.Equal(session, McpCommand.DiscoverProject(ShellPaths.GitBash(session), current).Root);
    }

    [Fact]
    public void ResolvesTheFileOfAnEdit()
    {
        using TempFolder temp = TempFolder.Create();
        string root = temp.UnityProject("Game");
        string file = Path.Combine(root, "Assets", "Player.cs");

        Assert.Equal(file, HookCommand.ResolveEditedFile(file, workingDirectory: null));
        Assert.Equal(file, HookCommand.ResolveEditedFile(file, Path.Combine(temp.RootPath, "Elsewhere")));
        Assert.Equal(file, HookCommand.ResolveEditedFile(Path.Combine("Assets", "Player.cs"), root));
        Assert.Equal(file, HookCommand.ResolveEditedFile(Path.Combine("Game", "Assets", "Player.cs"), temp.RootPath + Path.DirectorySeparatorChar));
        if (OperatingSystem.IsWindows())
        {
            Assert.Equal(file, HookCommand.ResolveEditedFile(ShellPaths.GitBash(file), root));
            Assert.Equal(file, HookCommand.ResolveEditedFile("Assets/Player.cs", ShellPaths.GitBash(root)));
        }
    }
}
