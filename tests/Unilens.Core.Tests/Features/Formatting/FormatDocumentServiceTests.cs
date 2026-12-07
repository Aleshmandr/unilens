using System.Text;
using Unilens.Features.Formatting;
using Unilens.Tests.Features.Refactoring;

namespace Unilens.Tests.Features.Formatting;

public sealed class FormatDocumentServiceTests : IDisposable
{
    private readonly RefactoringFixture _fixture = new();

    public void Dispose() => _fixture.Dispose();

    [Fact]
    public async Task FormatsWithTheEditorConfigAndKeepsCrlfWithoutFinalNewline()
    {
        await _fixture.LoadAsync();

        string output = await FormatAsync(["Assets/Scripts/Messy.cs"]);

        Assert.StartsWith("Done: format 1 file: 6 lines changed in 1 file.", output, StringComparison.Ordinal);
        Assert.Equal(
            "namespace Arena\r\n{\r\n    public class Messy\r\n    {\r\n        public int Value(int a, int b)\r\n        {\r\n" +
            "            if (a > b) { return a; }\r\n            return b;\r\n        }\r\n    }\r\n}",
            Encoding.UTF8.GetString(_fixture.Project.ReadBytes("Assets/Scripts/Messy.cs")));
    }

    [Fact]
    public async Task HonoursTabsAndBracesOnTheSameLineFromANestedEditorConfig()
    {
        await _fixture.LoadAsync();

        await FormatAsync(["Assets/Formatting/Tabbed.cs"]);

        Assert.Equal(
            "namespace Arena.Formatting {\n\tpublic class Tabbed {\n\t\tpublic int Value(int a, int b) {\n\t\t\tif (a > b) {\n\t\t\t\treturn a;\n\t\t\t}\n" +
            "\t\t\treturn b;\n\t\t}\n\t}\n}\n",
            Encoding.UTF8.GetString(_fixture.Project.ReadBytes("Assets/Formatting/Tabbed.cs")));
    }

    [Fact]
    public async Task KeepsTheSpaceBetweenAttributeListsOnOneLine()
    {
        _fixture.Project.WriteText(
            "Assets/Scripts/Attributed.cs",
            "using UnityEngine;\n\nnamespace Arena\n{\n    public class Attributed : MonoBehaviour\n    {\n        [SerializeField] [Range(0f, 1f)] private float  speed;\n        [SerializeField][Min(0f)] private float range;\n        [SerializeField] [Tooltip(\"Far.\")]\n        private float reach;\n    }\n}\n");
        await _fixture.LoadAsync();

        await FormatAsync(["Assets/Scripts/Attributed.cs"]);

        string text = _fixture.ReadLf("Assets/Scripts/Attributed.cs");
        Assert.Contains("\n        [SerializeField] [Range(0f, 1f)] private float speed;\n", text, StringComparison.Ordinal);
        Assert.Contains("\n        [SerializeField][Min(0f)] private float range;\n", text, StringComparison.Ordinal);
        Assert.Contains("\n        [SerializeField] [Tooltip(\"Far.\")]\n        private float reach;\n", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task FormatsOnlyTheGivenLines()
    {
        await _fixture.LoadAsync();

        await _fixture.Format.FormatAsync(await _fixture.SolutionAsync(), ["Assets/Scripts/Messy.cs"], new FormatOptions(StartLine: 7, EndLine: 7), RefactoringFixture.Token);

        string text = _fixture.ReadLf("Assets/Scripts/Messy.cs");
        Assert.Contains("\npublic class Messy\n", text, StringComparison.Ordinal);
        Assert.Contains("\n            if (a > b) { return a; }\n", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task LeavesAttributeSpacingOutsideTheGivenLines()
    {
        _fixture.Project.WriteText(
            "Assets/Scripts/Attributed.cs",
            "using UnityEngine;\n\nnamespace Arena\n{\n    public class Attributed : MonoBehaviour\n    {\n        [SerializeField]   [HideInInspector] private int a;\n\n        private void Go()\n        {\n            int  x=1;\n        }\n    }\n}\n");
        await _fixture.LoadAsync();

        await _fixture.Format.FormatAsync(await _fixture.SolutionAsync(), ["Assets/Scripts/Attributed.cs"], new FormatOptions(StartLine: 11, EndLine: 11), RefactoringFixture.Token);

        string text = _fixture.ReadLf("Assets/Scripts/Attributed.cs");
        Assert.Contains("\n        [SerializeField]   [HideInInspector] private int a;\n", text, StringComparison.Ordinal);
        Assert.Contains("\n            int x = 1;\n", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task PreviewReportsChangedLinesAndWritesNothing()
    {
        await _fixture.LoadAsync();
        byte[] before = _fixture.Project.ReadBytes("Assets/Scripts/Messy.cs");

        string output = await FormatAsync(["Assets/Scripts/Messy.cs", "Assets/Scripts/Loot.cs"], preview: true);

        Assert.StartsWith("Preview of format 2 files: 6 lines changed in 1 file. Nothing was written.\nAssets/Scripts/Messy.cs: 6 lines changed\n", output, StringComparison.Ordinal);
        Assert.Equal(before, _fixture.Project.ReadBytes("Assets/Scripts/Messy.cs"));
    }

    [Fact]
    public async Task ReportsAFormattedFileAndInputsItCannotUse()
    {
        await _fixture.LoadAsync();

        Assert.Equal("Nothing to change: format 1 file.", await FormatAsync(["Assets/Scripts/Loot.cs"]));
        Assert.Equal("Assets/Nope.cs: not a C# file of the loaded projects.", await FormatAsync(["Assets/Nope.cs"]));
        Assert.Equal(
            "startLine and endLine apply to one file; give a single file.",
            await _fixture.Format.FormatAsync(await _fixture.SolutionAsync(), ["Assets/Scripts/Messy.cs", "Assets/Scripts/Loot.cs"], new FormatOptions(StartLine: 1), RefactoringFixture.Token));
        Assert.StartsWith(
            "Lines 5-90 are outside Assets/Scripts/Messy.cs",
            await _fixture.Format.FormatAsync(await _fixture.SolutionAsync(), ["Assets/Scripts/Messy.cs"], new FormatOptions(5, 90), RefactoringFixture.Token),
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task AFileWithoutLineBreaksGetsLfWhenNothingSetsTheLineEnding()
    {
        // The formatter breaks the line with its own new-line option, Environment.NewLine without an end_of_line setting.
        _fixture.Project.WriteText("Assets/Plain/.editorconfig", "[*.cs]\ncsharp_preserve_single_line_blocks = false\n");
        _fixture.Project.WriteText("Assets/Plain/OneLine.cs", "namespace Arena { public class OneLine { } }");
        await _fixture.LoadAsync();

        await FormatAsync(["Assets/Plain/OneLine.cs"]);

        string text = _fixture.Project.ReadText("Assets/Plain/OneLine.cs");
        Assert.StartsWith("namespace Arena\n{\n", text, StringComparison.Ordinal);
        Assert.DoesNotContain('\r', text);
    }

    [Theory]
    [InlineData("\n")]
    [InlineData("\r\n")]
    public async Task PreviewPointsAtTheReindentedLinesWhateverTheFilesLineEnding(string lineEnding)
    {
        // Without an end_of_line setting the formatter rewrites the line break before a re-indented line with the
        // platform's ending, which would make the change start on the line before.
        _fixture.Project.WriteText("Assets/Plain/Flat.cs", "namespace Arena\n{\npublic class Flat\n{\npublic int V() { return 1; }\n}\n}\n".Replace("\n", lineEnding, StringComparison.Ordinal));
        await _fixture.LoadAsync();

        string output = await FormatAsync(["Assets/Plain/Flat.cs"], preview: true);

        Assert.Equal(
            "Preview of format 1 file: 4 lines changed in 1 file. Nothing was written.\nAssets/Plain/Flat.cs: 4 lines changed\n" +
            "  Assets/Plain/Flat.cs:3:1  public class Flat\n  Assets/Plain/Flat.cs:4:1  {\n" +
            "  Assets/Plain/Flat.cs:5:1  public int V() { return 1; }\n  Assets/Plain/Flat.cs:6:1  }",
            output);
    }

    private async Task<string> FormatAsync(string[] files, bool preview = false) =>
        await _fixture.Format.FormatAsync(await _fixture.SolutionAsync(), files, new FormatOptions(Preview: preview), RefactoringFixture.Token);
}
