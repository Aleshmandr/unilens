using Unilens.Commands;
using Unilens.Projects;
using Unilens.Proxy;
using Unilens.Tests.Infrastructure;

namespace Unilens.Tests.Commands;

/// <summary>Which project <c>unilens mcp</c> serves, and what it says when it serves none.</summary>
public sealed class McpCommandTests
{
    [Fact]
    public void PrefersTheSessionFolderClaudeCodeNamesOverTheCurrentFolder()
    {
        using TempFolder temp = TempFolder.Create();
        string session = temp.UnityProject("Session");
        string current = temp.UnityProject("Current");

        Assert.Equal(session, McpCommand.DiscoverProject(session, current).Root);
        Assert.Equal(current, McpCommand.DiscoverProject(null, current).Root);
        Assert.Equal(current, McpCommand.DiscoverProject("", current).Root);
        Assert.Equal(current, McpCommand.DiscoverProject("Session", current).Root);
        Assert.Equal(current, McpCommand.DiscoverProject(Path.Combine(temp.RootPath, "Missing"), current).Root);
    }

    [Fact]
    public void FallsBackToTheCurrentFolderWhenTheSessionFolderHasNoProject()
    {
        using TempFolder temp = TempFolder.Create();
        string session = temp.Folder("Session/Empty/Deeper");
        string current = temp.UnityProject("Current");

        Assert.Equal(current, McpCommand.DiscoverProject(session, temp.Folder("Current/Assets")).Root);
    }

    [Fact]
    public void ListsTheProjectsBelowWhenThereAreSeveral()
    {
        using TempFolder temp = TempFolder.Create();
        string game = temp.UnityProject("client/Game");
        string sandbox = temp.UnityProject("Sandbox");

        ProjectDiscovery discovery = McpCommand.DiscoverProject(temp.RootPath, temp.RootPath);
        string text = FallbackServer.DescribeMissingProject(discovery);

        Assert.Null(discovery.Root);
        Assert.Contains($"- {game}\n", text, StringComparison.Ordinal);
        Assert.Contains($"- {sandbox}\n", text, StringComparison.Ordinal);
        Assert.Contains("unilens call <tool> '<json arguments>' --project <path>", text, StringComparison.Ordinal);
    }

    [Fact]
    public void SaysWhereItLookedWhenThereIsNoProject()
    {
        using TempFolder temp = TempFolder.Create();

        string text = FallbackServer.DescribeMissingProject(McpCommand.DiscoverProject(null, temp.Folder("repo")));

        Assert.StartsWith($"No Unity project found in {Path.Combine(temp.RootPath, "repo")}, its parent folders or its subfolders 2 levels down:", text, StringComparison.Ordinal);
    }
}
