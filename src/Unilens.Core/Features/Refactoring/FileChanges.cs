using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;

namespace Unilens.Features.Refactoring;

/// <summary>A place a refactoring edits, in the new text of a file (1-based).</summary>
/// <param name="Line">Line in the new text.</param>
/// <param name="Column">Column in the new text.</param>
/// <param name="LineText">The new text of that line.</param>
public sealed record EditPoint(int Line, int Column, string LineText);

/// <summary>One file a refactoring changes. Linked documents (the same file in several projects) count once.</summary>
/// <param name="Path">Absolute path before the change.</param>
/// <param name="Edits">The edits in the new text, in order.</param>
/// <param name="ChangedLineCount">How many lines of the old text the edits touch.</param>
/// <param name="MovedTo">The new absolute path when the file is renamed or moved.</param>
/// <param name="Deleted">Whether the file is deleted.</param>
public sealed record FileChange(string Path, ImmutableArray<EditPoint> Edits, int ChangedLineCount, string? MovedTo, bool Deleted)
{
    /// <summary>Whether the file text changes.</summary>
    public bool HasTextEdits => !Edits.IsEmpty;
}

/// <summary>Computes the files a new solution changes compared with the solution it was forked from.</summary>
public static class FileChanges
{
    /// <summary>The changed, moved and deleted files of <paramref name="newSolution"/>, ordered by path.</summary>
    public static async Task<ImmutableArray<FileChange>> ComputeAsync(Solution oldSolution, Solution newSolution, CancellationToken cancellationToken)
    {
        Dictionary<string, FileChange> byPath = new(PathComparer.Instance);
        SolutionChanges changes = newSolution.GetChanges(oldSolution);
        foreach (ProjectChanges project in changes.GetProjectChanges())
        {
            foreach (DocumentId id in project.GetChangedDocuments())
            {
                Document oldDocument = project.OldProject.GetDocument(id)!;
                Document newDocument = project.NewProject.GetDocument(id)!;
                if (oldDocument.FilePath is not { } path || byPath.ContainsKey(path))
                {
                    continue;
                }

                string? movedTo = newDocument.FilePath is { } newPath && !string.Equals(path, newPath, StringComparison.Ordinal) ? newPath : null;
                (ImmutableArray<EditPoint> edits, int changedLines) = await DescribeAsync(oldDocument, newDocument, cancellationToken).ConfigureAwait(false);
                if (!edits.IsEmpty || movedTo is not null)
                {
                    byPath[path] = new FileChange(path, edits, changedLines, movedTo, Deleted: false);
                }
            }

            foreach (DocumentId id in project.GetRemovedDocuments())
            {
                if (project.OldProject.GetDocument(id)?.FilePath is { } path && newSolution.GetDocumentIdsWithFilePath(path).IsEmpty)
                {
                    byPath[path] = new FileChange(path, [], 0, MovedTo: null, Deleted: true);
                }
            }
        }

        return [.. byPath.Values.OrderBy(c => c.Path, StringComparer.Ordinal)];
    }

    /// <summary>
    /// The edits between two versions of a document, and the old lines they touch. When both versions have as many
    /// tokens (a rename, formatting), the tokens are paired by index and each differing token or gap between tokens is one
    /// edit, so a rename counts one edit per renamed identifier. Otherwise the lines are compared.
    /// </summary>
    public static async Task<(ImmutableArray<EditPoint> Edits, int ChangedLineCount)> DescribeAsync(
        Document oldDocument,
        Document newDocument,
        CancellationToken cancellationToken)
    {
        SourceText oldText = await oldDocument.GetTextAsync(cancellationToken).ConfigureAwait(false);
        SourceText newText = await newDocument.GetTextAsync(cancellationToken).ConfigureAwait(false);
        if (oldText.ContentEquals(newText))
        {
            return ([], 0);
        }

        IReadOnlyList<TextChange>? changes = null;
        if (oldDocument.SupportsSyntaxTree
            && await oldDocument.GetSyntaxRootAsync(cancellationToken).ConfigureAwait(false) is { } oldRoot
            && await newDocument.GetSyntaxRootAsync(cancellationToken).ConfigureAwait(false) is { } newRoot)
        {
            changes = PairTokens(oldText, oldRoot, newText, newRoot);
        }

        return Describe(oldText, newText, changes ?? Diff(oldText, newText));
    }

    /// <summary>
    /// The changes between two versions with as many tokens, pairing the tokens by index: each token whose text differs
    /// is one change of the whole token, and each differing run of trivia between two tokens one change narrowed to the
    /// characters that differ. <c>null</c> when the token counts differ.
    /// </summary>
    public static IReadOnlyList<TextChange>? PairTokens(SourceText oldText, SyntaxNode oldRoot, SourceText newText, SyntaxNode newRoot)
    {
        List<SyntaxToken> oldTokens = [.. oldRoot.DescendantTokens()];
        List<SyntaxToken> newTokens = [.. newRoot.DescendantTokens()];
        if (oldTokens.Count != newTokens.Count)
        {
            return null;
        }

        List<TextChange> changes = [];
        int oldEnd = 0;
        int newEnd = 0;
        for (int index = 0; index <= oldTokens.Count; index++)
        {
            int oldStart = index < oldTokens.Count ? oldTokens[index].SpanStart : oldText.Length;
            int newStart = index < newTokens.Count ? newTokens[index].SpanStart : newText.Length;
            AddIfDifferent(changes, oldText, TextSpan.FromBounds(oldEnd, oldStart), newText, TextSpan.FromBounds(newEnd, newStart));
            if (index == oldTokens.Count)
            {
                break;
            }

            string newToken = newTokens[index].Text;
            if (!string.Equals(oldTokens[index].Text, newToken, StringComparison.Ordinal))
            {
                changes.Add(new TextChange(oldTokens[index].Span, newToken));
            }

            oldEnd = oldTokens[index].Span.End;
            newEnd = newTokens[index].Span.End;
        }

        return changes;
    }

    private static void AddIfDifferent(List<TextChange> changes, SourceText oldText, TextSpan oldSpan, SourceText newText, TextSpan newSpan) =>
        AddNarrowed(changes, oldText, oldSpan.Start, oldSpan.End, newText, newSpan.Start, newSpan.End);

    /// <summary>Adds the change of old [oldStart, oldStop) to new [newStart, newStop), without the characters both share at either end.</summary>
    private static void AddNarrowed(List<TextChange> changes, SourceText oldText, int oldStart, int oldStop, SourceText newText, int newStart, int newStop)
    {
        while (oldStart < oldStop && newStart < newStop && oldText[oldStart] == newText[newStart])
        {
            oldStart++;
            newStart++;
        }

        while (oldStop > oldStart && newStop > newStart && oldText[oldStop - 1] == newText[newStop - 1])
        {
            oldStop--;
            newStop--;
        }

        if (oldStop > oldStart || newStop > newStart)
        {
            changes.Add(new TextChange(TextSpan.FromBounds(oldStart, oldStop), newText.ToString(TextSpan.FromBounds(newStart, newStop))));
        }
    }

    /// <summary>The edits that turn <paramref name="oldText"/> into <paramref name="newText"/>, and the old lines they touch.</summary>
    public static (ImmutableArray<EditPoint> Edits, int ChangedLineCount) Describe(SourceText oldText, SourceText newText, IReadOnlyList<TextChange>? changes = null)
    {
        if (oldText.ContentEquals(newText))
        {
            return ([], 0);
        }

        changes ??= newText.GetTextChanges(oldText);
        if (changes.Count == 0 || (changes.Count == 1 && changes[0].Span.Length == oldText.Length))
        {
            changes = Diff(oldText, newText);
        }

        ImmutableArray<EditPoint>.Builder edits = ImmutableArray.CreateBuilder<EditPoint>(changes.Count);
        HashSet<int> oldLines = [];
        int delta = 0;
        foreach (TextChange change in changes.OrderBy(c => c.Span.Start))
        {
            int start = Math.Min(change.Span.Start + delta, newText.Length);
            TextLine line = newText.Lines.GetLineFromPosition(start);
            edits.Add(new EditPoint(line.LineNumber + 1, start - line.Start + 1, line.ToString()));
            int firstOld = oldText.Lines.GetLineFromPosition(change.Span.Start).LineNumber;
            int lastOld = oldText.Lines.GetLineFromPosition(change.Span.IsEmpty ? change.Span.Start : change.Span.End - 1).LineNumber;
            for (int number = firstOld; number <= lastOld; number++)
            {
                oldLines.Add(number);
            }

            delta += (change.NewText?.Length ?? 0) - change.Span.Length;
        }

        return (edits.ToImmutable(), oldLines.Count);
    }

    /// <summary>Cells of the line table beyond which the changed middle of a file counts as one change.</summary>
    private const long MaxDiffCells = 4_000_000;

    /// <summary>
    /// A line diff: the common prefix and suffix of lines are skipped, the lines between are matched by their longest
    /// common subsequence, and each run of unmatched lines becomes one change, narrowed to the characters that differ.
    /// </summary>
    public static IReadOnlyList<TextChange> Diff(SourceText oldText, SourceText newText)
    {
        int oldCount = oldText.Lines.Count;
        int newCount = newText.Lines.Count;
        int prefix = 0;
        while (prefix < oldCount && prefix < newCount && LineEquals(oldText.Lines[prefix], newText.Lines[prefix]))
        {
            prefix++;
        }

        int suffix = 0;
        while (suffix < oldCount - prefix && suffix < newCount - prefix
            && LineEquals(oldText.Lines[oldCount - 1 - suffix], newText.Lines[newCount - 1 - suffix]))
        {
            suffix++;
        }

        int n = oldCount - prefix - suffix;
        int m = newCount - prefix - suffix;
        List<TextChange> changes = [];
        if ((long)(n + 1) * (m + 1) > MaxDiffCells)
        {
            AddChange(changes, oldText, newText, prefix, prefix + n, prefix, prefix + m);
            return changes;
        }

        int[,] common = new int[n + 1, m + 1];
        for (int i = n - 1; i >= 0; i--)
        {
            for (int j = m - 1; j >= 0; j--)
            {
                common[i, j] = LineEquals(oldText.Lines[prefix + i], newText.Lines[prefix + j])
                    ? common[i + 1, j + 1] + 1
                    : Math.Max(common[i + 1, j], common[i, j + 1]);
            }
        }

        int oldIndex = 0;
        int newIndex = 0;
        while (oldIndex < n || newIndex < m)
        {
            if (oldIndex < n && newIndex < m && LineEquals(oldText.Lines[prefix + oldIndex], newText.Lines[prefix + newIndex]))
            {
                oldIndex++;
                newIndex++;
                continue;
            }

            int oldStart = oldIndex;
            int newStart = newIndex;
            while ((oldIndex < n || newIndex < m)
                && !(oldIndex < n && newIndex < m && LineEquals(oldText.Lines[prefix + oldIndex], newText.Lines[prefix + newIndex])))
            {
                if (newIndex < m && (oldIndex == n || common[oldIndex, newIndex + 1] >= common[oldIndex + 1, newIndex]))
                {
                    newIndex++;
                }
                else
                {
                    oldIndex++;
                }
            }

            AddChange(changes, oldText, newText, prefix + oldStart, prefix + oldIndex, prefix + newStart, prefix + newIndex);
        }

        return changes;
    }

    /// <summary>Old lines [oldFirst, oldEnd) become new lines [newFirst, newEnd), narrowed to the characters that differ.</summary>
    private static void AddChange(List<TextChange> changes, SourceText oldText, SourceText newText, int oldFirst, int oldEnd, int newFirst, int newEnd)
    {
        int oldStart = oldFirst < oldText.Lines.Count ? oldText.Lines[oldFirst].Start : oldText.Length;
        int oldStop = oldEnd > oldFirst ? oldText.Lines[oldEnd - 1].EndIncludingLineBreak : oldStart;
        int newStart = newFirst < newText.Lines.Count ? newText.Lines[newFirst].Start : newText.Length;
        int newStop = newEnd > newFirst ? newText.Lines[newEnd - 1].EndIncludingLineBreak : newStart;
        AddNarrowed(changes, oldText, oldStart, oldStop, newText, newStart, newStop);
    }

    private static bool LineEquals(TextLine left, TextLine right) =>
        left.SpanIncludingLineBreak.Length == right.SpanIncludingLineBreak.Length
        && string.Equals(left.Text!.ToString(left.SpanIncludingLineBreak), right.Text!.ToString(right.SpanIncludingLineBreak), StringComparison.Ordinal);
}
