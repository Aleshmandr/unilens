using System.Collections.Concurrent;
using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;

namespace Unilens.Features.Refactoring;

/// <summary>
/// The conflict check of a refactoring: compiler errors that a change introduces in the documents it touches or that
/// mention a name it introduces. Errors are compared per document and error id, so errors that existed before do not
/// count.
/// </summary>
public static class NewErrorCheck
{
    /// <summary>Errors that <paramref name="after"/> has and <paramref name="before"/> had not, in the given documents.</summary>
    public static async Task<ImmutableArray<Diagnostic>> FindAsync(
        Solution before,
        Solution after,
        IEnumerable<DocumentId> documentIds,
        CancellationToken cancellationToken)
    {
        ConcurrentBag<Diagnostic> found = [];
        ParallelOptions options = new() { CancellationToken = cancellationToken, MaxDegreeOfParallelism = Environment.ProcessorCount };
        await Parallel.ForEachAsync(documentIds.Distinct(), options, async (id, token) =>
        {
            if (after.GetDocument(id) is not { } newDocument)
            {
                return;
            }

            ImmutableArray<Diagnostic> newErrors = await GetErrorsAsync(newDocument, token).ConfigureAwait(false);
            if (newErrors.IsEmpty)
            {
                return;
            }

            ImmutableArray<Diagnostic> oldErrors = before.GetDocument(id) is { } oldDocument
                ? await GetErrorsAsync(oldDocument, token).ConfigureAwait(false)
                : [];
            Dictionary<string, int> oldCounts = oldErrors.GroupBy(d => d.Id).ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
            foreach (IGrouping<string, Diagnostic> group in newErrors.GroupBy(d => d.Id))
            {
                if (group.Count() > oldCounts.GetValueOrDefault(group.Key))
                {
                    foreach (Diagnostic diagnostic in group)
                    {
                        found.Add(diagnostic);
                    }
                }
            }
        }).ConfigureAwait(false);

        return [.. found
            .OrderBy(d => d.Location.SourceTree?.FilePath, StringComparer.Ordinal)
            .ThenBy(d => d.Location.SourceSpan.Start)
            .DistinctBy(d => (d.Location.SourceTree?.FilePath, d.Location.SourceSpan, d.Id))];
    }

    /// <summary>
    /// Documents of <paramref name="projectId"/> and of the projects that depend on it whose text contains
    /// <paramref name="identifier"/>: where a new name can clash with existing code.
    /// </summary>
    public static async Task<ImmutableArray<DocumentId>> FindDocumentsMentioningAsync(
        Solution solution,
        ProjectId projectId,
        string identifier,
        CancellationToken cancellationToken)
    {
        IEnumerable<ProjectId> projects = solution.GetProjectDependencyGraph()
            .GetProjectsThatTransitivelyDependOnThisProject(projectId)
            .Prepend(projectId);
        ConcurrentBag<DocumentId> found = [];
        ParallelOptions options = new() { CancellationToken = cancellationToken, MaxDegreeOfParallelism = Environment.ProcessorCount };
        await Parallel.ForEachAsync(projects.SelectMany(id => solution.GetProject(id)?.Documents ?? []), options, async (document, token) =>
        {
            SourceText text = await document.GetTextAsync(token).ConfigureAwait(false);
            if (text.ToString().Contains(identifier, StringComparison.Ordinal))
            {
                found.Add(document.Id);
            }
        }).ConfigureAwait(false);
        return [.. found];
    }

    /// <summary>The ids of documents whose text differs between the two solutions.</summary>
    public static IEnumerable<DocumentId> ChangedDocuments(Solution before, Solution after) =>
        after.GetChanges(before).GetProjectChanges().SelectMany(p => p.GetChangedDocuments(onlyGetDocumentsWithTextChanges: true));

    private static async Task<ImmutableArray<Diagnostic>> GetErrorsAsync(Document document, CancellationToken cancellationToken)
    {
        SemanticModel? model = await document.GetSemanticModelAsync(cancellationToken).ConfigureAwait(false);
        return model is null
            ? []
            : [.. model.GetDiagnostics(cancellationToken: cancellationToken).Where(d => d.Severity == DiagnosticSeverity.Error)];
    }
}
