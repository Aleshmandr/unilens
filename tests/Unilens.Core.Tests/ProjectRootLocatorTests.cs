using Unilens.Projects;
using Unilens.Tests.Infrastructure;

namespace Unilens.Tests;

public sealed class ProjectRootLocatorTests
{
    [Fact]
    public void ReturnsNullOutsideUnityProject()
    {
        string folder = Directory.CreateTempSubdirectory("unilens-").FullName;
        Assert.Null(ProjectRootLocator.Find(folder));
    }

    [Fact]
    public void FindsTheRootFromAFileOrFolderInside()
    {
        using FixtureProject fixture = FixtureProject.Create();

        Assert.Equal(fixture.RootPath, ProjectRootLocator.Find(fixture.GetPath("Assets/Scripts/Player.cs")));
        Assert.Equal(fixture.RootPath, ProjectRootLocator.Find(fixture.GetPath("Assets/Scripts")));
        Assert.Equal(fixture.RootPath, ProjectRootLocator.Find(fixture.RootPath));
    }

    [Fact]
    public void DiscoversTheProjectThatContainsTheFolderWithoutSearchingBelow()
    {
        using TempFolder temp = TempFolder.Create();
        string root = temp.UnityProject("Game");
        temp.UnityProject("Game/Samples/Other");

        ProjectDiscovery discovery = ProjectRootLocator.Discover(temp.Folder("Game/Assets/Scripts"));

        Assert.Equal(root, discovery.Root);
        Assert.False(discovery.SearchedBelow);
        Assert.Empty(discovery.ProjectsBelow);
    }

    [Theory]
    [InlineData("UnityProject")]
    [InlineData("client/Game")]
    public void DiscoversTheOnlyProjectInASubfolderTwoLevelsDown(string relativePath)
    {
        using TempFolder temp = TempFolder.Create();
        string root = temp.UnityProject(relativePath);
        temp.Folder("docs/images");
        temp.Folder("server/src/main");

        ProjectDiscovery discovery = ProjectRootLocator.Discover(temp.RootPath);

        Assert.Equal(root, discovery.Root);
        Assert.Equal([root], discovery.ProjectsBelow);
        Assert.True(discovery.SearchedBelow);
        Assert.False(discovery.SearchCut);
    }

    [Fact]
    public void ListsSeveralProjectsBelowWithoutChoosingOne()
    {
        using TempFolder temp = TempFolder.Create();
        string game = temp.UnityProject("Game");
        string tools = temp.UnityProject("tools/Sandbox");

        ProjectDiscovery discovery = ProjectRootLocator.Discover(temp.RootPath);

        Assert.Null(discovery.Root);
        Assert.Equal([game, tools], discovery.ProjectsBelow);
    }

    [Fact]
    public void SkipsDeepHiddenLinkedAndBuildFolders()
    {
        using TempFolder temp = TempFolder.Create();
        using TempFolder elsewhere = TempFolder.Create();
        temp.UnityProject("a/b/TooDeep");
        temp.UnityProject(".hidden/Game");
        temp.UnityProject("Library/Game");
        temp.UnityProject("node_modules/Game");
        temp.UnityProject("Samples~/Game");
        Directory.CreateSymbolicLink(Path.Combine(temp.RootPath, "Linked"), elsewhere.UnityProject("Game"));

        ProjectDiscovery discovery = ProjectRootLocator.Discover(temp.RootPath);

        Assert.Null(discovery.Root);
        Assert.Empty(discovery.ProjectsBelow);
        Assert.True(discovery.SearchedBelow);
    }

    [Fact]
    public void DoesNotChooseAProjectWhenTheSearchStoppedAtItsLimit()
    {
        using TempFolder temp = TempFolder.Create();
        string root = temp.UnityProject("a");
        for (int index = 0; index < 5; index++)
        {
            temp.Folder($"folder{index}/sub");
        }

        ProjectDiscovery discovery = ProjectRootLocator.Discover(temp.RootPath, new ProjectSearchLimits { MaxFolders = 6, MaxDepth = 2 });
        ProjectDiscovery complete = ProjectRootLocator.Discover(temp.RootPath, new ProjectSearchLimits { MaxFolders = 20, MaxDepth = 2 });

        Assert.True(discovery.SearchCut);
        Assert.Null(discovery.Root);
        Assert.Equal(root, complete.Root);
    }

    [Fact]
    public void NeverSearchesBelowAHomeFolderOrTheRootOfTheFileSystem()
    {
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

        Assert.False(ProjectRootLocator.Discover(home).SearchedBelow);
        Assert.False(ProjectRootLocator.Discover(Path.GetPathRoot(home) ?? "/").SearchedBelow);
    }
}
