using Unilens.Tests.Infrastructure;

namespace Unilens.Tests;

public sealed class PathUtilitiesTests
{
    [Fact]
    public void NormalizesToAFullPathWithoutATrailingSeparator()
    {
        string expected = Path.GetFullPath("/projects/Game");

        Assert.Equal(expected, PathUtilities.Normalize("/projects/Game/"));
        Assert.Equal(expected, PathUtilities.Normalize("/projects/Game/Assets/.."));
    }

    [Theory]
    [InlineData("/projects/Game/Assets/A.cs", "/projects/Game", true)]
    [InlineData("/projects/Game", "/projects/Game", true)]
    [InlineData("/projects/GameOther/A.cs", "/projects/Game", false)]
    [InlineData("/projects/A.cs", "/projects/Game", false)]
    public void TellsWhetherAPathIsUnderAFolder(string path, string directory, bool expected) =>
        Assert.Equal(expected, PathUtilities.IsUnder(path, directory));

    [Fact]
    public void FindsTheCaseOnDisk()
    {
        string folder = Directory.CreateTempSubdirectory("unilens-case-").FullName;
        try
        {
            Directory.CreateDirectory(Path.Combine(folder, "Assets", "Scripts"));
            string typed = Path.Combine(folder, "assets", "SCRIPTS", "Missing.cs");

            string real = PathUtilities.GetRealCase(typed);

            string expected = PathUtilities.IsCaseInsensitive ? Path.Combine(folder, "Assets", "Scripts", "Missing.cs") : typed;
            Assert.Equal(expected, real);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public void ResolvesSymbolicLinksAlongAPath()
    {
        // Relative links: a junction always names an absolute path.
        FileLinks.SkipUnlessSymbolicLinksWork();
        string folder = Directory.CreateTempSubdirectory("unilens-links-").FullName;
        try
        {
            string real = Directory.CreateDirectory(Path.Combine(folder, "Real", "Project")).FullName;
            string physical = PathUtilities.ResolveLinks(real);
            // A relative link to a folder, and a link to that link.
            Directory.CreateSymbolicLink(Path.Combine(folder, "Relative"), Path.Combine("Real", "Project"));
            Directory.CreateSymbolicLink(Path.Combine(folder, "Chained"), Path.Combine(folder, "Relative"));
            // A cycle is kept as far as it resolves, never followed forever.
            Directory.CreateSymbolicLink(Path.Combine(folder, "Loop"), Path.Combine(folder, "Loop"));

            Assert.Equal(physical, PathUtilities.ResolveLinks(Path.Combine(folder, "Relative")));
            Assert.Equal(physical, PathUtilities.ResolveLinks(Path.Combine(folder, "Chained") + Path.DirectorySeparatorChar));
            Assert.Equal(Path.Combine(physical, "Assets", "Missing.cs"), PathUtilities.ResolveLinks(Path.Combine(folder, "Chained", "Assets", "Missing.cs")));
            Assert.EndsWith("Loop", PathUtilities.ResolveLinks(Path.Combine(folder, "Loop")), StringComparison.Ordinal);
            Assert.Null(new DirectoryInfo(physical).LinkTarget);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }
}
