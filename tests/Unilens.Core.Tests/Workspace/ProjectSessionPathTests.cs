using Unilens.Tests.Infrastructure;
using Unilens.Workspace;

namespace Unilens.Tests.Workspace;

/// <summary>How a session reads the paths tools are given and spells the paths tools report.</summary>
public sealed class ProjectSessionPathTests : IDisposable
{
    private readonly TempFolder _temp = TempFolder.Create();
    private readonly ProjectSession _session;
    private readonly string _file;

    public ProjectSessionPathTests()
    {
        string root = _temp.UnityProject("Game");
        _session = new ProjectSession(new ProjectSessionOptions { RootPath = root, WatchFiles = false, WarmUp = false });
        _file = Path.Combine(_session.RootPath, "Assets", "Scripts", "Player.cs");
    }

    public void Dispose()
    {
        _session.Dispose();
        _temp.Dispose();
    }

    [Fact]
    public void ReportsPathsWithForwardSlashesOnEveryPlatform()
    {
        string outside = Path.Combine(_temp.RootPath, "Other", "Tool.cs");

        Assert.Equal("Assets/Scripts/Player.cs", _session.ToRelativePath(_file));
        Assert.Equal("Assets/Scripts/Player.cs", _session.ToRelativePath("Assets/Scripts/Player.cs"));
        Assert.Equal(PathUtilities.ToForwardSlashes(outside), _session.ToRelativePath(outside));
        Assert.DoesNotContain('\\', _session.ToRelativePath(outside));
        Assert.Equal(_file, _session.ToAbsolutePath("Assets/Scripts/Player.cs"));
        Assert.Equal(_file, _session.ToAbsolutePath(@"Assets\Scripts\Player.cs"));
        Assert.Equal(_file, _session.ToAbsolutePath($"  {_file}  "));
    }

    [Fact]
    public void ReadsGitBashAndWslPathsOnWindows()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Git Bash and WSL spell Windows drive paths.");
        string missing = Path.Combine(_session.RootPath, "Assets", "Missing.cs");

        Assert.Equal(_file, _session.ToAbsolutePath(ShellPaths.GitBash(_file)));
        Assert.Equal(_file, _session.ToAbsolutePath(ShellPaths.Wsl(_file)));
        Assert.Equal("Assets/Scripts/Player.cs", _session.ToRelativePath(ShellPaths.GitBash(_file)));
        Assert.Equal("Assets/Scripts/Player.cs", _session.ToRelativePath(ShellPaths.Wsl(_file)));
        Assert.Equal("Assets/Scripts/Player.cs", _session.ToRelativePath(char.ToLowerInvariant(_file[0]) + _file[1..]));
        Assert.Equal("Assets/Scripts/Player.cs", _session.ToRelativePath(_file.Replace('\\', '/')));
        Assert.Equal(_file, _session.ToAbsolutePath(@"\\?\" + _file));
        Assert.Equal("Assets/Scripts/Player.cs", _session.ToRelativePath(@"\\?\" + _file));
        Assert.Equal("Assets/Missing.cs does not exist.", _session.DescribeMissingFile(ShellPaths.GitBash(missing)));
        Assert.Equal("Assets/Missing.cs does not exist.", _session.DescribeMissingFile(@"\\?\" + missing));
        // A path rooted on no drive lies on the project's drive, whatever the daemon's current folder is, and backslashes
        // never make a Git Bash path: \c\x is not C:\x.
        Assert.Equal(_file, _session.ToAbsolutePath(_file[2..]));
        Assert.Equal(_file[..3] + @"c\Scripts\A.cs", _session.ToAbsolutePath(@"\c\Scripts\A.cs"));
    }
}
