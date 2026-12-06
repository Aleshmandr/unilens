using System.Collections.Concurrent;
using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Text;

namespace Unilens.Features.Refactoring;

/// <summary>
/// Finds a symbol's name in inactive <c>#if</c> branches. The workspace compiles the editor's defines, so code under
/// <c>#if UNITY_IOS</c>, <c>#if !UNITY_EDITOR</c> or <c>#if DEVELOPMENT_BUILD</c> is text the compiler never binds: a rename
/// does not change it and a reference search does not see it, yet a player build compiles it.
/// </summary>
public static class InactiveCodeSearch
{
    /// <summary>
    /// Identifiers in inactive code that equal the name of <paramref name="symbol"/> (for an attribute class, also its
    /// name without <c>Attribute</c>), in its project and the projects that depend on it; for a local or parameter, in
    /// the member that declares it. Matched by name only, so some may name something else.
    /// </summary>
    public static async Task<ImmutableArray<Location>> FindAsync(Solution solution, ProjectId projectId, ISymbol symbol, CancellationToken cancellationToken)
    {
        HashSet<string> names = new(StringComparer.Ordinal) { symbol.Name };
        if (symbol is INamedTypeSymbol && symbol.Name.EndsWith("Attribute", StringComparison.Ordinal) && symbol.Name.Length > "Attribute".Length)
        {
            names.Add(symbol.Name[..^"Attribute".Length]);
        }

        List<(SyntaxTree Tree, TextSpan Span)>? scope = null;
        IEnumerable<Document> documents;
        if (symbol is ILocalSymbol or IParameterSymbol or ITypeParameterSymbol or IRangeVariableSymbol or ILabelSymbol)
        {
            scope = [.. (symbol.ContainingSymbol?.DeclaringSyntaxReferences ?? []).Select(r => (r.SyntaxTree, r.Span))];
            documents = scope.Select(s => solution.GetDocument(s.Tree)).OfType<Document>().Distinct();
        }
        else
        {
            documents = solution.GetProjectDependencyGraph()
                .GetProjectsThatTransitivelyDependOnThisProject(projectId)
                .Prepend(projectId)
                .SelectMany(id => solution.GetProject(id)?.Documents ?? []);
        }

        ConcurrentBag<Location> found = [];
        ParallelOptions options = new() { CancellationToken = cancellationToken, MaxDegreeOfParallelism = Environment.ProcessorCount };
        await Parallel.ForEachAsync(documents, options, async (document, token) =>
        {
            SourceText text = await document.GetTextAsync(token).ConfigureAwait(false);
            string content = text.ToString();
            if (!names.Any(name => content.Contains(name, StringComparison.Ordinal))
                || await document.GetSyntaxRootAsync(token).ConfigureAwait(false) is not { } root)
            {
                return;
            }

            foreach (SyntaxTrivia trivia in root.DescendantTrivia(descendIntoTrivia: true).Where(t => t.IsKind(SyntaxKind.DisabledTextTrivia)))
            {
                if (scope is not null && !scope.Any(s => s.Tree == root.SyntaxTree && s.Span.Contains(trivia.Span)))
                {
                    continue;
                }

                foreach (SyntaxToken identifier in SyntaxFactory.ParseTokens(trivia.ToString(), initialTokenPosition: trivia.SpanStart))
                {
                    if (identifier.IsKind(SyntaxKind.IdentifierToken) && names.Contains(identifier.ValueText))
                    {
                        found.Add(Location.Create(root.SyntaxTree, identifier.Span));
                    }
                }
            }
        }).ConfigureAwait(false);

        return [.. found
            .DistinctBy(l => (l.SourceTree?.FilePath, l.SourceSpan))
            .OrderBy(l => l.SourceTree?.FilePath, StringComparer.Ordinal)
            .ThenBy(l => l.SourceSpan.Start)];
    }
}
