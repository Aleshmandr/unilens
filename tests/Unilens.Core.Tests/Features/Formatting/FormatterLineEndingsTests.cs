using Microsoft.CodeAnalysis.Text;
using Unilens.Features.Formatting;

namespace Unilens.Tests.Features.Formatting;

/// <summary>Line breaks the formatter writes, matched to the file's own.</summary>
public sealed class FormatterLineEndingsTests
{
    private static readonly Dictionary<string, string> NoEditorConfig = [];

    [Theory]
    [InlineData("a\nb\n", "a\r\n    b\n", "a\n    b\n")]
    [InlineData("a\r\nb\r\n", "a\n    b\r\n", "a\r\n    b\r\n")]
    [InlineData("a { b }", "a\r\n{\r\n    b\r\n}", "a\n{\n    b\n}")]
    [InlineData("a { b }", "a\n{\n    b\n}", "a\n{\n    b\n}")]
    public void UsesTheOriginalsOnlyLineEndingOrLf(string original, string formatted, string expected) =>
        Assert.Equal(expected, FormatterLineEndings.Match(SourceText.From(original), SourceText.From(formatted), NoEditorConfig).ToString());

    [Fact]
    public void LeavesTheFormattersLineBreaksWhenEditorConfigSetsThemOrTheOriginalMixesThem()
    {
        SourceText formatted = SourceText.From("a\r\n    b\n");

        Assert.Same(formatted, FormatterLineEndings.Match(SourceText.From("a\nb\n"), formatted, new Dictionary<string, string> { ["end_of_line"] = "crlf" }));
        Assert.Same(formatted, FormatterLineEndings.Match(SourceText.From("a\r\nb\n"), formatted, NoEditorConfig));
    }

    [Theory]
    [InlineData("", "\n")]
    [InlineData("a", "\n")]
    [InlineData("a\r\nb\r\n", "\r\n")]
    [InlineData("a\rb", "\r")]
    [InlineData("a\nb\r\n", null)]
    [InlineData("a\r\nb\r", null)]
    public void FindsTheOnlyLineEnding(string text, string? expected) => Assert.Equal(expected, FormatterLineEndings.GetOnlyLineEnding(text));
}
