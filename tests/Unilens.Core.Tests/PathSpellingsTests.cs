using System.Runtime.InteropServices;
using Unilens.Instances;
using Unilens.Tests.Infrastructure;

namespace Unilens.Tests;

/// <summary>
/// Spellings of one path: on Windows a drive letter in either case, 8.3 short names, a <c>\\?\</c> prefix, and the
/// paths of Git Bash and WSL that agents pass.
/// </summary>
public sealed class PathSpellingsTests
{
    [Fact]
    public void GivesEverySpellingOfAFolderOneDaemonOnWindows()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Drive letters and \\\\?\\ prefixes are Windows spellings.");
        using TempFolder temp = TempFolder.Create();
        string project = temp.Folder("Unity Project");
        DaemonIdentity identity = DaemonIdentity.Create(project);
        string root = PathUtilities.GetRealCase(project);

        Assert.True(char.IsAsciiLetterUpper(root[0]), root);
        Assert.Equal(':', root[1]);
        Assert.False(Path.EndsInDirectorySeparator(root), root);
        Assert.EndsWith(@"\Unity Project", root, StringComparison.Ordinal);
        Assert.Equal(root, PathUtilities.GetRealCase(Path.Combine(temp.RootPath, "unity project")));
        string[] spellings =
        [
            char.ToLowerInvariant(project[0]) + project[1..],
            project.ToUpperInvariant(),
            project.ToLowerInvariant(),
            project.Replace('\\', '/') + "/",
            @"\\?\" + project,
        ];
        foreach (string spelling in spellings)
        {
            Assert.Equal(root, PathUtilities.GetRealCase(spelling));
            Assert.Equal(identity, DaemonIdentity.Create(spelling));
        }
    }

    [Fact]
    public void ExpandsShortNamesOnWindows()
    {
        // Path.GetFullPath does the expanding; this pins that GetRealCase keeps relying on it, \\?\ paths included,
        // which GetFullPath leaves alone.
        Assert.SkipUnless(OperatingSystem.IsWindows(), "8.3 short names are a Windows spelling.");
        using TempFolder temp = TempFolder.Create();
        // A name longer than eight characters with a space gets a short name where the volume makes them.
        string project = temp.Folder("Unity Project Folder");
        string shortPath = GetShortPath(project);
        Assert.SkipWhen(string.Equals(shortPath, project, StringComparison.OrdinalIgnoreCase), $"The volume of {project} makes no 8.3 short names.");
        string root = PathUtilities.GetRealCase(project);

        Assert.DoesNotContain('~', root);
        Assert.Equal(root, PathUtilities.GetRealCase(shortPath));
        Assert.Equal(root, PathUtilities.GetRealCase(char.ToLowerInvariant(shortPath[0]) + shortPath[1..].ToLowerInvariant()));
        Assert.Equal(root, PathUtilities.GetRealCase(@"\\?\" + shortPath));
        Assert.Equal(DaemonIdentity.Create(project), DaemonIdentity.Create(shortPath));
        Assert.Equal(DaemonIdentity.Create(project), DaemonIdentity.Create(@"\\?\" + shortPath));
        // Below the folder, names that do not exist keep the case they were given.
        Assert.Equal(Path.Combine(root, "Missing", "Folder"), PathUtilities.GetRealCase(Path.Combine(shortPath, "Missing", "Folder")));
        // Client paths (tool arguments, --project) read short names as well.
        Assert.Equal(
            Path.Combine(project, "Assets", "A.cs"),
            PathUtilities.ToFullPath(Path.Combine(shortPath, "Assets", "A.cs"), temp.RootPath),
            StringComparer.OrdinalIgnoreCase);
    }

    [Fact]
    public void GivesEverySpellingOfAUncFolderOneDaemonOnWindows()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "UNC paths are a Windows spelling.");
        using TempFolder temp = TempFolder.Create();
        string project = temp.Folder("Unity Project");
        // The administrative share of the folder's drive stands in for a network share.
        string unc = $@"\\localhost\{char.ToUpperInvariant(project[0])}$\{project[3..]}";
        Assert.SkipUnless(Directory.Exists(unc), $"The administrative share {unc} cannot be read here.");
        DaemonIdentity identity = DaemonIdentity.Create(unc);
        string root = PathUtilities.GetRealCase(unc);

        Assert.StartsWith($@"\\localhost\{char.ToLowerInvariant(project[0])}$\", root, StringComparison.Ordinal);
        Assert.EndsWith(@"\Unity Project", root, StringComparison.Ordinal);
        string[] spellings =
        [
            unc.ToUpperInvariant(),
            unc.ToLowerInvariant(),
            $@"\\LocalHost\{char.ToLowerInvariant(project[0])}$\{project[3..]}",
            unc.Replace('\\', '/') + "/",
            @"\\?\UNC\" + unc[2..].ToUpperInvariant(),
        ];
        foreach (string spelling in spellings)
        {
            Assert.Equal(root, PathUtilities.GetRealCase(spelling));
            Assert.Equal(identity, DaemonIdentity.Create(spelling));
        }
    }

    [Theory]
    [InlineData("/c/Users/dev/Game", @"C:\Users\dev\Game")]
    [InlineData("/C/Users/dev/Game", @"C:\Users\dev\Game")]
    [InlineData("/d/", @"D:\")]
    [InlineData("/c", @"C:\")]
    [InlineData("/mnt/c/Users/dev/Game/Assets/A.cs", @"C:\Users\dev\Game\Assets\A.cs")]
    [InlineData("/mnt/e", @"E:\")]
    [InlineData("/cygdrive/c/Users/dev/Game", @"C:\Users\dev\Game")]
    public void ReadsGitBashAndWslDrivePathsOnWindows(string posix, string windows) =>
        Assert.Equal(OperatingSystem.IsWindows() ? windows : posix, PathUtilities.FromPosixDrivePath(posix));

    [Theory]
    [InlineData("/cd/Users")]
    [InlineData("/mnt")]
    [InlineData("/mnt/")]
    [InlineData("/mnt/cd/Users")]
    [InlineData("/cygdrive")]
    [InlineData("/Users/dev")]
    [InlineData("/")]
    [InlineData("//server/share")]
    [InlineData("C:/Users/dev")]
    [InlineData("Assets/A.cs")]
    [InlineData("")]
    public void KeepsOtherPathsAsTheyAre(string path) => Assert.Equal(path, PathUtilities.FromPosixDrivePath(path));

    [Fact]
    public void ResolvesClientPathsAgainstABaseFolder()
    {
        string baseFolder = Path.GetFullPath(OperatingSystem.IsWindows() ? @"D:\work\Game" : "/work/Game");
        string file = Path.Combine(baseFolder, "Assets", "A.cs");

        Assert.Equal(file, PathUtilities.ToFullPath("Assets/A.cs", baseFolder));
        Assert.Equal(file, PathUtilities.ToFullPath(file, baseFolder));
        Assert.Equal(baseFolder, PathUtilities.ToFullPath(baseFolder + Path.DirectorySeparatorChar, baseFolder));
        Assert.Equal(baseFolder, PathUtilities.ToFullPath(string.Empty, baseFolder));
        if (OperatingSystem.IsWindows())
        {
            Assert.Equal(file, PathUtilities.ToFullPath(@"Assets\A.cs", baseFolder));
            Assert.Equal(file, PathUtilities.ToFullPath("D:/work/Game/Assets/A.cs", baseFolder));
            Assert.Equal(file, PathUtilities.ToFullPath("/d/work/Game/Assets/A.cs", baseFolder));
            Assert.Equal(file, PathUtilities.ToFullPath("/mnt/d/work/Game/Assets/A.cs", baseFolder));
            Assert.Equal(@"C:\Users\dev\A.cs", PathUtilities.ToFullPath("/c/Users/dev/A.cs", baseFolder));
            // Rooted on no drive: the base folder's drive, never the current folder's.
            Assert.Equal(@"D:\Other\A.cs", PathUtilities.ToFullPath(@"\Other\A.cs", baseFolder));
            Assert.Equal(@"\\server\share\Game", PathUtilities.ToFullPath("//server/share/Game", baseFolder));
        }
        else
        {
            Assert.Equal("/c/Users/dev/A.cs", PathUtilities.ToFullPath("/c/Users/dev/A.cs", baseFolder));
            Assert.Equal("/mnt/c/Users/dev/A.cs", PathUtilities.ToFullPath("/mnt/c/Users/dev/A.cs", baseFolder));
        }
    }

    private static string GetShortPath(string path)
    {
        // A short name can be longer than its long one ("a b" is "AB~1"); a short answer is the size needed.
        char[] buffer = new char[path.Length + 256];
        uint length = GetShortPathName(path, buffer, (uint)buffer.Length);
        if (length >= buffer.Length)
        {
            buffer = new char[length];
            length = GetShortPathName(path, buffer, (uint)buffer.Length);
        }

        Assert.True(length > 0 && length < buffer.Length, $"GetShortPathNameW failed for {path}: error {Marshal.GetLastPInvokeError()}");
        return new string(buffer, 0, (int)length);
    }

    [DllImport("kernel32.dll", EntryPoint = "GetShortPathNameW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetShortPathName(string longPath, [Out] char[] shortPath, uint bufferLength);
}
