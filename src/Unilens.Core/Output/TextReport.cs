using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;
using Unilens.Workspace;

namespace Unilens.Output;

/// <summary>
/// Builds the compact plain-text output of a tool: one result per line as <c>path:line:col  line text</c>, paths
/// relative to the project root with forward slashes, 1-based positions, lists cut at a limit with <c>… and N more</c>.
/// </summary>
public sealed class TextReport
{
    /// <summary>The longest line text kept in a location line; longer text is cut with an ellipsis.</summary>
    public const int MaxLineTextLength = 160;

    private readonly StringBuilder _builder = new();
    private readonly ProjectSession _session;

    public TextReport(ProjectSession session)
    {
        _session = session;
    }

    /// <summary>Whether nothing has been written.</summary>
    public bool IsEmpty => _builder.Length == 0;

    /// <summary>Appends a line of text.</summary>
    public TextReport Line(string text = "")
    {
        _builder.Append(text).Append('\n');
        return this;
    }

    /// <summary>Appends <c>path:line:col  text</c> for a file position (1-based line and column).</summary>
    public TextReport Location(string path, int line, int column, string? lineText = null, string? note = null)
    {
        _builder.Append(FormatLocation(path, line, column));
        AppendTail(lineText, note);
        return this;
    }

    /// <summary>Appends a source location with the trimmed text of its line; a non-source location as its assembly.</summary>
    public TextReport Location(Location location, string? note = null)
    {
        _builder.Append(FormatLocation(location, out string? lineText));
        AppendTail(lineText, note);
        return this;
    }

    /// <summary>
    /// Appends up to <paramref name="limit"/> items, one or more lines each, then <c>… and N more</c> when the list was
    /// cut. A limit of zero or less means no limit.
    /// </summary>
    public TextReport List<T>(IReadOnlyCollection<T> items, int limit, Action<TextReport, T> appendItem)
    {
        int count = 0;
        foreach (T item in items)
        {
            if (limit > 0 && count == limit)
            {
                break;
            }

            appendItem(this, item);
            count++;
        }

        if (limit > 0 && items.Count > limit)
        {
            Line(MoreLine(items.Count - limit));
        }

        return this;
    }

    /// <summary>The text: lines joined by <c>\n</c>, no trailing newline.</summary>
    public override string ToString() => _builder.ToString().TrimEnd('\n');

    /// <summary><c>… and N more</c>.</summary>
    public static string MoreLine(int remaining) => $"… and {remaining} more";

    /// <summary><c>path:line:col</c> with the path relative to the root (forward slashes).</summary>
    public string FormatLocation(string path, int line, int column) => $"{_session.ToRelativePath(path)}:{line}:{column}";

    /// <summary>
    /// <c>path:line:col</c> for a source location and its trimmed line text; <c>AssemblyName (metadata)</c> or
    /// <c>(no location)</c> otherwise.
    /// </summary>
    public string FormatLocation(Location location, out string? lineText)
    {
        lineText = null;
        if (location.IsInSource && location.SourceTree is { } tree)
        {
            FileLinePositionSpan span = location.GetLineSpan();
            SourceText text = tree.GetText();
            if (span.StartLinePosition.Line < text.Lines.Count)
            {
                lineText = text.Lines[span.StartLinePosition.Line].ToString();
            }

            return FormatLocation(span.Path, span.StartLinePosition.Line + 1, span.StartLinePosition.Character + 1);
        }

        if (location.IsInMetadata && location.MetadataModule is { } module)
        {
            return $"{module.ContainingAssembly?.Name ?? module.Name} (metadata)";
        }

        return "(no location)";
    }

    /// <summary>Trims a line of source and cuts it at <see cref="MaxLineTextLength"/>.</summary>
    public static string TrimLineText(string text)
    {
        string trimmed = text.Trim();
        return trimmed.Length <= MaxLineTextLength ? trimmed : trimmed[..(MaxLineTextLength - 1)] + "…";
    }

    private void AppendTail(string? lineText, string? note)
    {
        if (!string.IsNullOrWhiteSpace(lineText))
        {
            _builder.Append("  ").Append(TrimLineText(lineText));
        }

        if (!string.IsNullOrWhiteSpace(note))
        {
            _builder.Append("  [").Append(note).Append(']');
        }

        _builder.Append('\n');
    }
}
