using Unilens.Projects;
using Unilens.Tests.Infrastructure;

namespace Unilens.Tests.Projects;

/// <summary>How the paths git writes into <c>.git</c> files and administrative folders are read.</summary>
public sealed class GitWorktreesTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ReadsWorktreePathsThatGitInWslOrMsysWroteOnWindows(bool wsl)
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Git in WSL and MSYS spell Windows drive paths.");
        using TempFolder temp = TempFolder.Create();
        string main = temp.Folder("Main");
        string git = GitLayout.InitMain(main);
        string worktree = Path.Combine(temp.RootPath, "Feature");
        GitLayout.AddWorktree(git, "feature", worktree);
        string admin = Path.Combine(git, "worktrees", "feature");
        Func<string, string> spell = wsl ? ShellPaths.Wsl : ShellPaths.GitBash;
        File.WriteAllText(Path.Combine(worktree, ".git"), $"gitdir: {spell(admin)}\n");
        File.WriteAllText(Path.Combine(admin, "commondir"), spell(git) + "\n");
        File.WriteAllText(Path.Combine(admin, "gitdir"), spell(Path.Combine(worktree, ".git")) + "\n");

        GitCheckout checkout = Assert.IsType<GitCheckout>(GitWorktrees.FindCheckout(Path.Combine(worktree, "Assets")));

        Assert.True(checkout.IsLinkedWorktree);
        Assert.Equal(PathUtilities.ResolveLinks(git), checkout.CommonDirectory, ignoreCase: true);
        GitWorkingTree other = Assert.Single(GitWorktrees.FindOtherWorkingTrees(checkout));
        Assert.Equal(main, other.Top, ignoreCase: true);
        Assert.True(GitWorktrees.IsInOtherWorktreeOfSameRepository(worktree, main));
        Assert.Single(GitWorktrees.FindOtherWorkingTrees(Assert.IsType<GitCheckout>(GitWorktrees.FindCheckout(main))));
    }
}
