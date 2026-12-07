using System.Text;
using Unilens.Tests.Infrastructure;

namespace Unilens.Tests;

/// <summary>Reading files while other programs save them.</summary>
public sealed class SharedFilesTests
{
    [Theory]
    [InlineData("utf-8")]
    [InlineData("utf-8 with a byte order mark")]
    [InlineData("utf-16le")]
    [InlineData("utf-16be")]
    [InlineData("empty")]
    public async Task ReadsAsTheFileClassDoes(string encoding)
    {
        using TempFolder temp = TempFolder.Create();
        string path = Path.Combine(temp.RootPath, "File.txt");
        File.WriteAllBytes(path, encoding switch
        {
            "utf-8" => Encoding.UTF8.GetBytes("Проект\r\nline two\nend"),
            "utf-8 with a byte order mark" => [.. Encoding.UTF8.GetPreamble(), .. Encoding.UTF8.GetBytes("Проект\nend\n")],
            "utf-16le" => [.. Encoding.Unicode.GetPreamble(), .. Encoding.Unicode.GetBytes("Проект\r\nend")],
            "utf-16be" => [.. Encoding.BigEndianUnicode.GetPreamble(), .. Encoding.BigEndianUnicode.GetBytes("Проект\nend")],
            _ => [],
        });

        Assert.Equal(File.ReadAllBytes(path), SharedFiles.ReadAllBytes(path));
        Assert.Equal(File.ReadAllText(path), SharedFiles.ReadAllText(path));
        Assert.Equal(File.ReadAllText(path), await SharedFiles.ReadAllTextAsync(path, TestContext.Current.CancellationToken));
        Assert.Equal(File.ReadLines(path), SharedFiles.ReadLines(path));
        using StreamReader reader = SharedFiles.OpenText(path);
        Assert.Equal(File.ReadAllText(path), reader.ReadToEnd());
    }

    [Fact]
    public void AMissingFileFailsAsWithTheFileClass()
    {
        using TempFolder temp = TempFolder.Create();
        string path = Path.Combine(temp.RootPath, "Missing.txt");

        Assert.Throws<FileNotFoundException>(() => SharedFiles.ReadAllBytes(path));
        Assert.Throws<FileNotFoundException>(() => SharedFiles.ReadAllText(path));
        Assert.Throws<FileNotFoundException>(() => SharedFiles.ReadLines(path).ToList());
        Assert.Throws<DirectoryNotFoundException>(() => SharedFiles.ReadAllText(Path.Combine(temp.RootPath, "Missing", "File.txt")));
    }

    [Fact]
    public void AFileCutDuringTheReadFailsAsWithTheFileClass()
    {
        // Writers are shared, so a file can shrink between taking its length and reading it. Part of a file taken for
        // all of it would be cached as its content; File.ReadAllBytes throws instead, and TextFiles retries.
        using CutStream stream = new([1, 2, 3], reportedLength: 5);

        Assert.Throws<EndOfStreamException>(() => SharedFiles.ReadAllBytes(stream, "Scene.unity"));
    }

    [Theory]
    [InlineData("delete and write anew")]
    [InlineData("move aside and write anew")]
    [InlineData("replace with another file")]
    [InlineData("write in place")]
    public void AFileBeingReadCanBeSavedMeanwhile(string save)
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Skip("Only Windows refuses to delete, rename or write a file that another process reads without sharing that.");
        }

        using TempFolder temp = TempFolder.Create();
        string path = Path.Combine(temp.RootPath, "Scene.unity");
        Func<IDisposable>[] readers =
        [
            () => SharedFiles.OpenRead(path),
            () => SharedFiles.OpenText(path),
            () => SharedFiles.OpenHandle(path),
            () =>
            {
                IEnumerator<string> lines = SharedFiles.ReadLines(path).GetEnumerator();
                Assert.True(lines.MoveNext());
                return lines;
            },
        ];

        foreach (Func<IDisposable> reader in readers)
        {
            File.WriteAllText(path, "old\nlines\n");
            using (reader())
            {
                Save(path, save, "new");
            }

            Assert.Equal("new", File.ReadAllText(path));
        }

        // What the readers of the File class allowed.
        File.WriteAllText(path, "old\nlines\n");
        using (File.OpenRead(path))
        {
            Assert.ThrowsAny<IOException>(() => Save(path, save, "new"));
        }
    }

    // Git replaces a file by deleting it and writing a new one, some editors move the old file aside first, others replace
    // it with a file written beside it (ReplaceFile) or write in place. Renaming another file over it with MoveFileEx
    // (File.Move with overwrite) fails on Windows while any process has it open, whatever it shares (measured on build
    // 22624), so that save is not among these.
    private static void Save(string path, string save, string text)
    {
        switch (save)
        {
            case "delete and write anew":
                File.Delete(path);
                File.WriteAllText(path, text);
                break;
            case "move aside and write anew":
                File.Move(path, path + ".old");
                File.WriteAllText(path, text);
                File.Delete(path + ".old");
                break;
            case "replace with another file":
                File.WriteAllText(path + ".tmp", text);
                File.Replace(path + ".tmp", path, destinationBackupFileName: null);
                break;
            default:
                File.WriteAllText(path, text);
                break;
        }
    }

    /// <summary>A stream that reports more bytes than it holds, as a file cut after its length was read.</summary>
    private sealed class CutStream(byte[] content, long reportedLength) : MemoryStream(content)
    {
        public override long Length => reportedLength;
    }
}
