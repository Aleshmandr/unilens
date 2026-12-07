using System.IO.MemoryMappedFiles;
using System.Runtime.Versioning;
using System.Text;
using Unilens.Tests.Infrastructure;
using Unilens.Workspace;

namespace Unilens.Tests.Workspace;

public sealed class TextFilesTests
{
    private static readonly Dictionary<string, string> NoEditorConfig = [];

    [Theory]
    [InlineData("a\r\nb\r\nc\n", "\r\n")]
    [InlineData("a\nb\nc\r\n", "\n")]
    [InlineData("a\rb", "\r")]
    [InlineData("no line breaks", null)]
    public void FindsTheDominantLineEnding(string text, string? expected) => Assert.Equal(expected, TextFiles.GetDominantLineEnding(text));

    [Theory]
    [InlineData("a\nb\r\nc", "\r\n", true, "a\r\nb\r\nc\r\n")]
    [InlineData("a\r\nb\r\n\r\n", "\n", false, "a\nb")]
    [InlineData("a\r\nb\n", "\n", null, "a\nb\n")]
    [InlineData("a\r\nb", "\n", null, "a\nb")]
    public void NormalizesLineBreaksAndTheFinalNewline(string text, string lineEnding, bool? finalNewline, string expected) =>
        Assert.Equal(expected, TextFiles.Normalize(text, new TextFileFormat(lineEnding, finalNewline, TextFiles.Utf8NoBom)));

    [Fact]
    public void DetectsByteOrderMarks()
    {
        Assert.Same(TextFiles.Utf8WithBom, TextFiles.DetectEncoding([0xEF, 0xBB, 0xBF, (byte)'a']));
        Assert.Same(TextFiles.Utf8NoBom, TextFiles.DetectEncoding("a"u8));
        Assert.Equal(Encoding.Unicode, TextFiles.DetectEncoding([0xFF, 0xFE, (byte)'a', 0]));
        Assert.Same(TextFiles.LegacySingleByte, TextFiles.DetectEncoding([(byte)'a', 0xE9]));
    }

    [Fact]
    public void WriteReplacesAFileWithoutLeavingATemporaryOne()
    {
        string folder = Directory.CreateTempSubdirectory("unilens-text-").FullName;
        string path = Path.Combine(folder, "File.cs");
        File.WriteAllText(path, "old");

        TextFiles.Write(path, "new", TextFiles.Utf8NoBom);

        Assert.Equal("new", File.ReadAllText(path));
        Assert.Equal([path], Directory.GetFiles(folder));
    }

    [Fact]
    public void WriteFailsOnACharacterTheLegacyEncodingCannotHold()
    {
        string path = Path.Combine(Directory.CreateTempSubdirectory("unilens-text-").FullName, "File.cs");
        File.WriteAllBytes(path, [(byte)'a', 0xE9]);

        Assert.Throws<EncoderFallbackException>(() => TextFiles.Write(path, "\u0416", TextFiles.LegacySingleByte));
        Assert.Equal([(byte)'a', 0xE9], File.ReadAllBytes(path));
    }

    [Fact]
    public void AnExistingFileKeepsItsFormat()
    {
        string path = Path.Combine(Directory.CreateTempSubdirectory("unilens-text-").FullName, "File.cs");
        File.WriteAllBytes(path, [0xEF, 0xBB, 0xBF, .. "a\r\nb"u8]);

        TextFileFormat format = TextFiles.GetFormat(path, "x\ny\n", NoEditorConfig);

        Assert.Equal("\r\n", format.LineEnding);
        Assert.False(format.FinalNewline);
        Assert.Same(TextFiles.Utf8WithBom, format.Encoding);
    }

    [Fact]
    public void EditorConfigOverridesTheFilesLineEndingButNotItsByteOrderMark()
    {
        string path = Path.Combine(Directory.CreateTempSubdirectory("unilens-text-").FullName, "File.cs");
        File.WriteAllBytes(path, [0xEF, 0xBB, 0xBF, .. "a\r\nb\r\n"u8]);
        Dictionary<string, string> editorConfig = new() { ["end_of_line"] = "lf", ["insert_final_newline"] = "false", ["charset"] = "utf-8" };

        TextFileFormat format = TextFiles.GetFormat(path, "x", editorConfig);

        Assert.Equal("\n", format.LineEnding);
        Assert.False(format.FinalNewline);
        Assert.Same(TextFiles.Utf8WithBom, format.Encoding);
    }

    [Fact]
    public void ANewFileFollowsEditorConfigOrItsOwnText()
    {
        string folder = Directory.CreateTempSubdirectory("unilens-text-").FullName;
        Dictionary<string, string> editorConfig = new() { ["charset"] = "utf-8-bom", ["insert_final_newline"] = "true" };

        TextFileFormat configured = TextFiles.GetFormat(Path.Combine(folder, "New.cs"), "a\r\nb", editorConfig);
        TextFileFormat plain = TextFiles.GetFormat(Path.Combine(folder, "New.cs"), "a\nb", NoEditorConfig);

        Assert.Same(TextFiles.Utf8WithBom, configured.Encoding);
        Assert.Equal("\r\n", configured.LineEnding);
        Assert.True(configured.FinalNewline);
        Assert.Same(TextFiles.Utf8NoBom, plain.Encoding);
        Assert.Equal("\n", plain.LineEnding);
        Assert.Null(plain.FinalNewline);
    }

    [Fact]
    public void WithoutAnyLineBreakToFollowANewFileUsesLfOnEveryPlatform()
    {
        using TempFolder temp = TempFolder.Create();
        string existing = Path.Combine(temp.RootPath, "OneLine.cs");
        File.WriteAllText(existing, "class A { }");
        Dictionary<string, string> editorConfig = new() { ["insert_final_newline"] = "true" };

        TextFileFormat created = TextFiles.GetFormat(Path.Combine(temp.RootPath, "New.cs"), "class B { }", editorConfig);
        TextFileFormat edited = TextFiles.GetFormat(existing, "class A { int x; }", editorConfig);

        Assert.Equal("\n", created.LineEnding);
        Assert.Equal("\n", edited.LineEnding);
        Assert.Equal("class B { }\n", TextFiles.Normalize("class B { }", created));
    }

    [Fact]
    public void WriteReplacesAFileThatAnotherProgramHasOpen()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Skip("Only Windows refuses to rename a file over one that another process has open.");
        }

        using TempFolder temp = TempFolder.Create();
        string path = Path.Combine(temp.RootPath, "File.cs");
        File.WriteAllText(path, "old");

        // A program that reads the file and lets others write it: Windows refuses the rename over the file with access
        // denied, so the write goes in place.
        using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        {
            TextFiles.Write(path, "new", TextFiles.Utf8NoBom);
        }

        Assert.Equal("new", File.ReadAllText(path));
        Assert.Equal([path], Directory.GetFiles(temp.RootPath));
    }

    [Fact]
    public void WriteLeavesAFileAsItWasWhenAnotherProgramHasItMappedAndTheTextIsShorter()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Skip("Only Windows refuses to shrink a file that another process has mapped.");
        }

        using TempFolder temp = TempFolder.Create();
        string path = Path.Combine(temp.RootPath, "File.cs");
        const string Old = "class A\n{\n    int b;\n    int c;\n}\n";
        File.WriteAllText(path, Old);

        // A program that reads the file through a mapped view and lets others write it: Windows refuses the rename, and
        // in place it refuses to cut the file shorter, but not to make it longer.
        using (FileStream reader = new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        using (MemoryMappedFile mapping = MemoryMappedFile.CreateFromFile(
            reader, null, 0, MemoryMappedFileAccess.Read, HandleInheritability.None, leaveOpen: true))
        using (mapping.CreateViewAccessor(0, 0, MemoryMappedFileAccess.Read))
        {
            Assert.Throws<IOException>(() => TextFiles.Write(path, "class A { }\n", TextFiles.Utf8NoBom));
            Assert.Equal(Old, File.ReadAllText(path));
            Assert.Equal([path], Directory.GetFiles(temp.RootPath));

            TextFiles.Write(path, Old + "// more\n", TextFiles.Utf8NoBom);
        }

        Assert.Equal(Old + "// more\n", File.ReadAllText(path));
        Assert.Equal([path], Directory.GetFiles(temp.RootPath));
    }

    [Theory]
    [InlineData("class A { }\n")]
    [InlineData("class A\n{\n    int b;\n    int c;\n    int d;\n}\n")]
    [SupportedOSPlatform("windows")]
    public void WriteLeavesAFileAsItWasWhenAnotherProgramHasLockedPartOfIt(string text)
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Skip("Only Windows writes a file in place when another process has it open.");
        }

        using TempFolder temp = TempFolder.Create();
        string path = Path.Combine(temp.RootPath, "File.cs");
        File.WriteAllText(path, "class A\n{\n    int b;\n    int c;\n}\n");
        byte[] old = File.ReadAllBytes(path);

        // A program that holds the file open and locks a byte of it: the rename is refused, and in place Windows would
        // refuse a write over that byte but not a byte order mark before it, nor cutting the file shorter.
        using (FileStream reader = new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        {
            reader.Lock(5, 1);
            Assert.Throws<IOException>(() => TextFiles.Write(path, text, TextFiles.Utf8WithBom));
            reader.Unlock(5, 1);
        }

        Assert.Equal(old, File.ReadAllBytes(path));
        Assert.Equal([path], Directory.GetFiles(temp.RootPath));
    }

    [Fact]
    public void ReadsAFileThatAnotherProgramWritesMeanwhile()
    {
        using TempFolder temp = TempFolder.Create();
        string path = Path.Combine(temp.RootPath, "File.cs");
        File.WriteAllText(path, "class A { }\n");

        // Unity and IDEs may hold a file open for writing; on Windows a reader that does not share writing fails then.
        using FileStream writer = new(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete);

        Assert.Equal("class A { }\n", TextFiles.TryRead(path)?.Text.ToString());
        Assert.Equal("\n", TextFiles.GetFormat(path, "x", NoEditorConfig).LineEnding);
    }
}
