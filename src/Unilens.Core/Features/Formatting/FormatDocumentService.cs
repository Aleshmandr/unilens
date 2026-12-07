using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Formatting;
using Microsoft.CodeAnalysis.Text;
using Unilens.Features.Refactoring;
using Unilens.Workspace;

namespace Unilens.Features.Formatting;

/// <summary>Options of <see cref="FormatDocumentService.FormatAsync"/>.</summary>
/// <param name="StartLine">First line to format (1-based), or <c>null</c> for the start of the file.</param>
/// <param name="EndLine">Last line to format (1-based, inclusive), or <c>null</c> for the end of the file.</param>
/// <param name="Preview">Describe the change without writing it.</param>
public sealed record FormatOptions(int? StartLine = null, int? EndLine = null, bool Preview = false);

/// <summary>
/// Formats documents with Roslyn's formatter and the file's <c>.editorconfig</c> (indentation, braces, spacing, new
/// lines). The session writer applies <c>end_of_line</c> and <c>insert_final_newline</c> when it writes the file.
/// </summary>
public sealed class FormatDocumentService
{
    private readonly ProjectSession _session;

    public FormatDocumentService(ProjectSession session)
    {
        _session = session;
    }

    /// <summary>Formats the given files (or a line range of one file) and returns the report.</summary>
    public async Task<string> FormatAsync(Solution solution, IReadOnlyList<string> files, FormatOptions options, CancellationToken cancellationToken)
    {
        DocumentSelection selection = DocumentSelection.Select(_session, solution, files, project: null);
        if (selection.Documents.IsEmpty)
        {
            return selection.Problems.IsEmpty ? "Give a file or files to format." : string.Join("\n", selection.Problems);
        }

        bool ranged = options.StartLine is not null || options.EndLine is not null;
        if (ranged && selection.Documents.Length > 1)
        {
            return "startLine and endLine apply to one file; give a single file.";
        }

        Solution newSolution = solution;
        foreach (Document document in selection.Documents)
        {
            SourceText text = await document.GetTextAsync(cancellationToken).ConfigureAwait(false);
            TextSpan span = new(0, text.Length);
            if (ranged)
            {
                int start = options.StartLine ?? 1;
                int end = options.EndLine ?? text.Lines.Count;
                if (start < 1 || end < start || end > text.Lines.Count)
                {
                    return $"Lines {start}-{end} are outside {_session.ToRelativePath(document.FilePath!)}, which has {text.Lines.Count} lines.";
                }

                span = TextSpan.FromBounds(text.Lines[start - 1].Start, text.Lines[end - 1].End);
            }

            Document formatted = await Formatter.FormatAsync(document, span, cancellationToken: cancellationToken).ConfigureAwait(false);
            SourceText newText = await KeepAttributeListSpacingAsync(document, formatted, span, cancellationToken).ConfigureAwait(false);
            newText = FormatterLineEndings.Match(text, newText, _session.GetEditorConfigOptions(document.FilePath!));
            if (!newText.ContentEquals(text))
            {
                newSolution = newSolution.WithDocumentText(solution.GetDocumentIdsWithFilePath(document.FilePath), newText, PreservationMode.PreserveIdentity);
            }
        }

        string scope = ranged
            ? $"lines {options.StartLine ?? 1}-{options.EndLine?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "end"} of {_session.ToRelativePath(selection.Documents[0].FilePath!)}"
            : RefactoringCommit.Count(selection.Documents.Length, "file");
        RefactoringPlan plan = new($"format {scope}") { CountLines = true };
        plan.Notes.AddRange(selection.Problems.Select(p => "Skipped " + p));
        return await RefactoringCommit.RunAsync(_session, solution, newSolution, plan, options.Preview, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Keeps attribute lists that share a line on one line, one space apart (<c>[SerializeField] [Min(0f)]</c>): the
    /// formatter joins them, or puts each on its own line when the member follows on the next line. Roslyn has no option
    /// for either, and Unity code and Rider keep them. Formatting keeps the tokens, so the tokens of both versions align
    /// by index. Only gaps in <paramref name="formattedSpan"/> change: a ranged format leaves the rest of the file alone.
    /// </summary>
    private static async Task<SourceText> KeepAttributeListSpacingAsync(Document original, Document formatted, TextSpan formattedSpan, CancellationToken cancellationToken)
    {
        SourceText newText = await formatted.GetTextAsync(cancellationToken).ConfigureAwait(false);
        if (await original.GetSyntaxRootAsync(cancellationToken).ConfigureAwait(false) is not { } oldRoot
            || await formatted.GetSyntaxRootAsync(cancellationToken).ConfigureAwait(false) is not { } newRoot)
        {
            return newText;
        }

        List<SyntaxToken> oldTokens = [.. oldRoot.DescendantTokens()];
        List<SyntaxToken> newTokens = [.. newRoot.DescendantTokens()];
        if (oldTokens.Count != newTokens.Count)
        {
            return newText;
        }

        SourceText oldText = await original.GetTextAsync(cancellationToken).ConfigureAwait(false);
        List<TextChange> restored = [];
        for (int index = 0; index + 1 < oldTokens.Count; index++)
        {
            if (!IsBetweenAttributeLists(oldTokens[index], oldTokens[index + 1]))
            {
                continue;
            }

            TextSpan oldGapSpan = TextSpan.FromBounds(oldTokens[index].Span.End, oldTokens[index + 1].SpanStart);
            if (!formattedSpan.IntersectsWith(oldGapSpan))
            {
                continue;
            }

            string oldGap = oldText.ToString(oldGapSpan);
            TextSpan newGap = TextSpan.FromBounds(newTokens[index].Span.End, newTokens[index + 1].SpanStart);
            if (oldGap.Length > 0 && oldGap.All(c => c is ' ' or '\t') && newText.ToString(newGap) != " ")
            {
                restored.Add(new TextChange(newGap, " "));
            }
        }

        return restored.Count == 0 ? newText : newText.WithChanges(restored);
    }

    private static bool IsBetweenAttributeLists(SyntaxToken close, SyntaxToken open) =>
        close.IsKind(SyntaxKind.CloseBracketToken) && close.Parent is AttributeListSyntax
        && open.IsKind(SyntaxKind.OpenBracketToken) && open.Parent is AttributeListSyntax;
}
