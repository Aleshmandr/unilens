using Unilens.Proxy;

namespace Unilens.Tests.Proxy;

/// <summary>The session's folder from a root's <c>file:</c> URI.</summary>
public sealed class SessionRootsTests
{
    [Fact]
    public void ReadsTheLocalPathOfAFileUri()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Equal(@"C:\Users\me\My Game", SessionRoots.ToLocalPath("file:///C:/Users/me/My%20Game"));
            Assert.Equal(@"C:\Users\me\Game", SessionRoots.ToLocalPath("file://localhost/C:/Users/me/Game"));
            Assert.Equal(@"\\server\share\Game", SessionRoots.ToLocalPath("file://server/share/Game"));
            Assert.Equal(@"c:\Games\#1", SessionRoots.ToLocalPath("file:///c:/Games/%231"));
        }
        else
        {
            Assert.Equal("/Users/me/My Game", SessionRoots.ToLocalPath("file:///Users/me/My%20Game"));
            Assert.Equal("/Users/me/Game", SessionRoots.ToLocalPath("file://localhost/Users/me/Game"));
            Assert.Equal("/Games/#1", SessionRoots.ToLocalPath("file:///Games/%231"));
            Assert.Equal("/Games/#1", SessionRoots.ToLocalPath("file:///Games/#1"));
            Assert.Equal("/Games/Проект", SessionRoots.ToLocalPath("file:///Games/%D0%9F%D1%80%D0%BE%D0%B5%D0%BA%D1%82"));
            Assert.Null(SessionRoots.ToLocalPath("file://server/share/Game"));
        }
    }

    [Fact]
    public void TakesNoOtherUri()
    {
        Assert.Null(SessionRoots.ToLocalPath(null));
        Assert.Null(SessionRoots.ToLocalPath(""));
        Assert.Null(SessionRoots.ToLocalPath("https://example.com/Game"));
        Assert.Null(SessionRoots.ToLocalPath("file:relative/Game"));
        Assert.Null(SessionRoots.ToLocalPath("/Users/me/Game"));
    }

    [Fact]
    public void TakesOnlyAFolderThatExists()
    {
        string folder = Directory.CreateTempSubdirectory("unilens-roots-").FullName;
        try
        {
            string file = Path.Combine(folder, "file.txt");
            File.WriteAllText(file, string.Empty);

            Assert.Equal(Path.TrimEndingDirectorySeparator(folder), SessionRoots.ToFolder(new Uri(folder + Path.DirectorySeparatorChar).AbsoluteUri));
            Assert.Null(SessionRoots.ToFolder(new Uri(file).AbsoluteUri));
            Assert.Null(SessionRoots.ToFolder(new Uri(Path.Combine(folder, "Missing")).AbsoluteUri));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }
}
