using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Unilens.Output;
using Unilens.Workspace;

namespace Unilens.Features.Refactoring;

/// <summary>What a refactoring is about to do, besides its new solution: a title, notes, warnings and file operations.</summary>
public sealed class RefactoringPlan
{
    public RefactoringPlan(string title)
    {
        Title = title;
    }

    /// <summary>What is done, for the first line: <c>rename field Arena.Enemy.health to hitPoints</c>.</summary>
    public string Title { get; }

    /// <summary>Facts the agent should know (attributes added, files renamed).</summary>
    public List<string> Notes { get; } = [];

    /// <summary>Things the agent must check or do itself (assets that call a method by name).</summary>
    public List<string> Warnings { get; } = [];

    /// <summary>Report changed lines instead of edits (formatting and sorting, where edits are runs of whitespace or tokens).</summary>
    public bool CountLines { get; init; }

    /// <summary>Moves and deletes performed with the text changes.</summary>
    public List<FileOperation> FileOperations { get; } = [];
}

/// <summary>
/// Writes a refactoring through <see cref="ProjectSession.ApplyChangesAsync"/>, or only describes it in preview mode, and
/// renders the compact report of either.
/// </summary>
public static class RefactoringCommit
{
    /// <summary>Edit lines shown in a preview before the list is cut.</summary>
    public const int PreviewEditLimit = 40;

    /// <summary>Applies (or previews) <paramref name="newSolution"/> and returns the report.</summary>
    public static async Task<string> RunAsync(
        ProjectSession session,
        Solution oldSolution,
        Solution newSolution,
        RefactoringPlan plan,
        bool preview,
        CancellationToken cancellationToken)
    {
        ImmutableArray<FileChange> changes = await FileChanges.ComputeAsync(oldSolution, newSolution, cancellationToken).ConfigureAwait(false);
        ImmutableArray<FileChange> all = AddFileOperations(session, changes, plan.FileOperations);
        TextReport report = new(session);
        if (all.IsEmpty)
        {
            report.Line($"Nothing to change: {plan.Title}.");
            AppendNotes(report, plan);
            return report.ToString();
        }

        if (preview)
        {
            report.Line($"Preview of {plan.Title}: {Summarize(all, plan.CountLines)}. Nothing was written.");
            AppendPreview(report, session, all, plan.CountLines);
            AppendNotes(report, plan);
            return report.ToString();
        }

        ApplyChangesResult result = await session.ApplyChangesAsync(newSolution, plan.FileOperations, cancellationToken).ConfigureAwait(false);
        if (!result.Succeeded && result.WrittenFiles.IsEmpty && result.MovedFiles.IsEmpty && result.DeletedFiles.IsEmpty)
        {
            report.Line($"Nothing was written: {result.Message ?? "the change could not be applied."}");
            return report.ToString();
        }

        report.Line($"Done: {plan.Title}: {Summarize(all, plan.CountLines)}.");
        AppendApplied(report, session, all, result, plan.CountLines);
        AppendNotes(report, plan);
        if (!result.Errors.IsEmpty)
        {
            report.Line("Errors (these files were not changed):");
            foreach (string error in result.Errors)
            {
                report.Line("  " + error);
            }
        }

        return report.ToString();
    }

    private static ImmutableArray<FileChange> AddFileOperations(ProjectSession session, ImmutableArray<FileChange> changes, List<FileOperation> operations)
    {
        Dictionary<string, FileChange> byPath = changes.ToDictionary(c => c.Path, PathComparer.Instance);
        foreach (FileOperation operation in operations)
        {
            switch (operation)
            {
                case MoveFileOperation move:
                    string from = session.ToAbsolutePath(move.From);
                    FileChange moved = byPath.GetValueOrDefault(from) ?? new FileChange(from, [], 0, null, false);
                    byPath[from] = moved with { MovedTo = session.ToAbsolutePath(move.To) };
                    break;
                case DeleteFileOperation delete:
                    string path = session.ToAbsolutePath(delete.Path);
                    byPath[path] = new FileChange(path, [], 0, null, Deleted: true);
                    break;
            }
        }

        return [.. byPath.Values.OrderBy(c => c.Path, StringComparer.Ordinal)];
    }

    private static string Summarize(ImmutableArray<FileChange> changes, bool countLines)
    {
        List<string> parts = [];
        ImmutableArray<FileChange> edited = [.. changes.Where(c => c.HasTextEdits && !c.Deleted)];
        if (!edited.IsEmpty)
        {
            string amount = countLines
                ? Count(edited.Sum(c => c.ChangedLineCount), "line") + " changed"
                : Count(edited.Sum(c => c.Edits.Length), "edit");
            parts.Add($"{amount} in {Count(edited.Length, "file")}");
        }

        int moved = changes.Count(c => c.MovedTo is not null);
        if (moved > 0)
        {
            parts.Add($"{Count(moved, "file")} renamed");
        }

        int deleted = changes.Count(c => c.Deleted);
        if (deleted > 0)
        {
            parts.Add($"{Count(deleted, "file")} deleted");
        }

        return string.Join(", ", parts);
    }

    private static void AppendPreview(TextReport report, ProjectSession session, ImmutableArray<FileChange> changes, bool countLines)
    {
        int shown = 0;
        int hidden = 0;
        foreach (FileChange change in changes)
        {
            report.Line(DescribeFile(session, change, countLines));
            IEnumerable<EditPoint> edits = countLines ? change.Edits.DistinctBy(e => e.Line) : change.Edits;
            foreach (EditPoint edit in edits)
            {
                if (shown == PreviewEditLimit)
                {
                    hidden++;
                    continue;
                }

                report.Line($"  {report.FormatLocation(change.MovedTo ?? change.Path, edit.Line, edit.Column)}  {TextReport.TrimLineText(edit.LineText)}".TrimEnd());
                shown++;
            }
        }

        if (hidden > 0)
        {
            report.Line(TextReport.MoreLine(hidden) + (countLines ? " changed lines" : " edits"));
        }
    }

    private static void AppendApplied(TextReport report, ProjectSession session, ImmutableArray<FileChange> changes, ApplyChangesResult result, bool countLines)
    {
        HashSet<string> written = new(result.WrittenFiles, PathComparer.Instance);
        HashSet<string> moved = new(result.MovedFiles.Select(m => m.From), PathComparer.Instance);
        HashSet<string> deleted = new(result.DeletedFiles, PathComparer.Instance);
        foreach (FileChange change in changes)
        {
            bool done = change.Deleted
                ? deleted.Contains(change.Path)
                : (!change.HasTextEdits || written.Contains(change.MovedTo ?? change.Path)) && (change.MovedTo is null || moved.Contains(change.Path));
            report.Line(DescribeFile(session, change, countLines) + (done ? string.Empty : "  (failed)"));
        }
    }

    private static string DescribeFile(ProjectSession session, FileChange change, bool countLines)
    {
        string path = session.ToRelativePath(change.Path);
        if (change.Deleted)
        {
            return $"{path}: deleted with its .meta";
        }

        List<string> parts = [];
        if (change.HasTextEdits)
        {
            parts.Add(countLines ? Count(change.ChangedLineCount, "line") + " changed" : Count(change.Edits.Length, "edit"));
        }

        if (change.MovedTo is { } target)
        {
            parts.Add($"renamed to {session.ToRelativePath(target)} with its .meta (GUID kept)");
        }

        return $"{path}: {string.Join(", ", parts)}";
    }

    private static void AppendNotes(TextReport report, RefactoringPlan plan)
    {
        foreach (string note in plan.Notes)
        {
            report.Line(note);
        }

        if (plan.Warnings.Count > 0)
        {
            report.Line("Warnings:");
            foreach (string warning in plan.Warnings)
            {
                report.Line("  " + warning);
            }
        }
    }

    internal static string Count(int count, string noun) => count == 1 ? $"1 {noun}" : $"{count} {noun}s";
}
