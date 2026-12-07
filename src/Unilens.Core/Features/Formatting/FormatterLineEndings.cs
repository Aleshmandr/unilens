using Microsoft.CodeAnalysis.Text;
using Unilens.Workspace;

namespace Unilens.Features.Formatting;

/// <summary>
/// Roslyn's formatter writes every line break it creates or rewrites (the one before a re-indented line too) with its
/// new-line option, which is <see cref="Environment.NewLine"/> unless <c>.editorconfig</c> sets <c>end_of_line</c>:
/// <c>"\r\n"</c> on Windows, <c>"\n"</c> elsewhere. In a file with the other ending, a preview would then point at the
/// line before each changed one, and a file without line breaks would be written with the platform's ending.
/// </summary>
internal static class FormatterLineEndings
{
    /// <summary>
    /// <paramref name="formatted"/> with the line endings of <paramref name="original"/>: its only ending, or <c>"\n"</c>
    /// when it has no line break, as <see cref="TextFiles.GetFormat"/> writes such a file. Unchanged when
    /// <c>.editorconfig</c> sets <c>end_of_line</c> (the formatter followed it) or when the original mixes endings (the
    /// formatter's breaks are then as good as any, and the writer settles them).
    /// </summary>
    public static SourceText Match(SourceText original, SourceText formatted, IReadOnlyDictionary<string, string> editorConfig)
    {
        if (editorConfig.GetValueOrDefault("end_of_line") is "lf" or "crlf" or "cr"
            || GetOnlyLineEnding(original.ToString()) is not { } lineEnding)
        {
            return formatted;
        }

        string text = formatted.ToString();
        string matched = TextFiles.Normalize(text, new TextFileFormat(lineEnding, FinalNewline: null, TextFiles.Utf8NoBom));
        return string.Equals(matched, text, StringComparison.Ordinal)
            ? formatted
            : SourceText.From(matched, formatted.Encoding, formatted.ChecksumAlgorithm);
    }

    /// <summary>The one line ending <paramref name="text"/> uses, <c>"\n"</c> when it has none, <c>null</c> when it mixes them.</summary>
    internal static string? GetOnlyLineEnding(string text)
    {
        string? found = null;
        for (int index = 0; index < text.Length; index++)
        {
            string? ending = text[index] switch
            {
                '\r' when index + 1 < text.Length && text[index + 1] == '\n' => "\r\n",
                '\r' => "\r",
                '\n' => "\n",
                _ => null,
            };
            if (ending is null)
            {
                continue;
            }

            if (found is not null && !string.Equals(found, ending, StringComparison.Ordinal))
            {
                return null;
            }

            found = ending;
            index += ending.Length - 1;
        }

        return found ?? "\n";
    }
}
