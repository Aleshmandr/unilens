using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;
using Unilens.Output;
using Unilens.Workspace;

namespace Unilens.Features.Navigation;

/// <summary>
/// A place in a source file, ready for output: relative path, 1-based line and column, and the trimmed text of the line.
/// Two places with the same <see cref="Key"/> are the same text in the same file, as with a file linked into several
/// projects.
/// </summary>
/// <param name="Path">Relative to the project root, forward slashes.</param>
/// <param name="Line">1-based line.</param>
/// <param name="Column">1-based column.</param>
/// <param name="LineText">The trimmed text of the line, cut at <see cref="TextReport.MaxLineTextLength"/>.</param>
/// <param name="IsGenerated">Whether the file is produced by a source generator rather than on disk.</param>
public sealed record SourcePlace(string Path, int Line, int Column, string LineText, bool IsGenerated)
{
    /// <summary><c>path:line:col</c>.</summary>
    public string Position => $"{Path}:{Line}:{Column}";

    /// <summary>The identity of the place across linked documents.</summary>
    public string Key => Position;

    /// <summary>The place of a source location; <c>null</c> for a location outside source.</summary>
    public static SourcePlace? From(Location location, Solution solution, ProjectSession session)
    {
        if (!location.IsInSource || location.SourceTree is not { } tree)
        {
            return null;
        }

        FileLinePositionSpan span = location.GetLineSpan();
        SourceText text = tree.GetText();
        int line = span.StartLinePosition.Line;
        string lineText = line < text.Lines.Count ? TextReport.TrimLineText(text.Lines[line].ToString()) : string.Empty;
        string path = string.IsNullOrEmpty(span.Path) ? tree.FilePath : span.Path;
        bool generated = solution.GetDocument(tree) is null;
        return new SourcePlace(session.ToRelativePath(path), line + 1, span.StartLinePosition.Character + 1, lineText, generated);
    }

    /// <summary>The distinct source places of a symbol's declarations, in file and line order.</summary>
    public static List<SourcePlace> OfDeclarations(ISymbol symbol, Solution solution, ProjectSession session) =>
        Distinct(NavigationSymbols.GetDeclarationLocations(symbol).Select(l => From(l, solution, session)));

    /// <summary>Drops nulls and duplicates (linked documents), sorted by path, line and column.</summary>
    public static List<SourcePlace> Distinct(IEnumerable<SourcePlace?> places) =>
        [.. places.OfType<SourcePlace>()
            .DistinctBy(p => p.Key)
            .OrderBy(p => p.IsGenerated)
            .ThenBy(p => p.Path, StringComparer.Ordinal)
            .ThenBy(p => p.Line)
            .ThenBy(p => p.Column)];
}
