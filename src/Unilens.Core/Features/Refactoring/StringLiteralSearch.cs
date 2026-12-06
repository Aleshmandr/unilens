using System.Collections.Concurrent;
using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Text;

namespace Unilens.Features.Refactoring;

/// <summary>
/// Finds string literals that equal a name: Unity code names members in strings (<c>FindProperty("health")</c>,
/// <c>Invoke("Fire", 1f)</c>, <c>SendMessage</c>), which a rename does not change and a deletion breaks.
/// </summary>
public static class StringLiteralSearch
{
    /// <summary>String literals whose value is one of <paramref name="values"/>, in the given project and its dependents.</summary>
    public static async Task<ImmutableArray<Location>> FindAsync(
        Solution solution,
        ProjectId projectId,
        IReadOnlyCollection<string> values,
        CancellationToken cancellationToken)
    {
        IEnumerable<Document> documents = solution.GetProjectDependencyGraph()
            .GetProjectsThatTransitivelyDependOnThisProject(projectId)
            .Prepend(projectId)
            .SelectMany(id => solution.GetProject(id)?.Documents ?? []);
        ConcurrentBag<Location> found = [];
        ParallelOptions options = new() { CancellationToken = cancellationToken, MaxDegreeOfParallelism = Environment.ProcessorCount };
        await Parallel.ForEachAsync(documents, options, async (document, token) =>
        {
            SourceText text = await document.GetTextAsync(token).ConfigureAwait(false);
            string content = text.ToString();
            if (!values.Any(value => content.Contains('"' + value + '"', StringComparison.Ordinal)))
            {
                return;
            }

            SyntaxNode? root = await document.GetSyntaxRootAsync(token).ConfigureAwait(false);
            foreach (SyntaxToken literal in root?.DescendantTokens().Where(t => t.IsKind(SyntaxKind.StringLiteralToken)) ?? [])
            {
                if (values.Contains(literal.ValueText))
                {
                    found.Add(literal.GetLocation());
                }
            }
        }).ConfigureAwait(false);

        return [.. found
            .DistinctBy(l => (l.SourceTree?.FilePath, l.SourceSpan))
            .OrderBy(l => l.SourceTree?.FilePath, StringComparer.Ordinal)
            .ThenBy(l => l.SourceSpan.Start)];
    }
}
