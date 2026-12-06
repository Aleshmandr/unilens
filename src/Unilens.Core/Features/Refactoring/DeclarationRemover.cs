using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace Unilens.Features.Refactoring;

/// <summary>
/// Removes the declarations of a symbol from the source: every part of a partial type or method, with attributes and
/// documentation comments, keeping preprocessor directives and the blank-line layout around it. A file left without
/// type declarations (and without code in inactive <c>#if</c> branches) is removed, so the session deletes it with its
/// <c>.meta</c>.
/// </summary>
public static class DeclarationRemover
{
    /// <summary>The solution without the declarations of <paramref name="symbol"/>.</summary>
    public static async Task<Solution> RemoveAsync(Solution solution, ISymbol symbol, CancellationToken cancellationToken)
    {
        foreach (IGrouping<string, SyntaxReference> file in GetDeclarations(symbol).GroupBy(r => r.SyntaxTree.FilePath, PathComparer.Instance))
        {
            ImmutableArray<DocumentId> ids = solution.GetDocumentIdsWithFilePath(file.Key);
            if (ids.IsEmpty || solution.GetDocument(ids[0]) is not { } document)
            {
                continue;
            }

            SyntaxNode root = (await document.GetSyntaxRootAsync(cancellationToken).ConfigureAwait(false))!;
            List<SyntaxNode> nodes = [.. file.Select(r => FindRemovableNode(root.FindNode(r.Span, getInnermostNodeForTie: true))).OfType<SyntaxNode>().Distinct()];
            if (nodes.Count == 0)
            {
                continue;
            }

            SyntaxNode newRoot = RemoveNodes(root, nodes);
            if (symbol is INamedTypeSymbol && !DeclaresAnything(newRoot))
            {
                solution = solution.RemoveDocuments(ids);
                continue;
            }

            SourceText oldText = await document.GetTextAsync(cancellationToken).ConfigureAwait(false);
            solution = solution.WithDocumentText(ids, newRoot.GetText(oldText.Encoding, oldText.ChecksumAlgorithm), PreservationMode.PreserveIdentity);
        }

        return solution;
    }

    /// <summary>Every declaration of the symbol, including the other part of a partial method.</summary>
    public static IEnumerable<SyntaxReference> GetDeclarations(ISymbol symbol)
    {
        IEnumerable<SyntaxReference> references = symbol.DeclaringSyntaxReferences;
        if (symbol is IMethodSymbol method)
        {
            IMethodSymbol? otherPart = method.PartialImplementationPart ?? method.PartialDefinitionPart;
            if (otherPart is not null)
            {
                references = references.Concat(otherPart.DeclaringSyntaxReferences);
            }
        }

        return references.DistinctBy(r => (r.SyntaxTree.FilePath, r.Span));
    }

    private static SyntaxNode? FindRemovableNode(SyntaxNode node)
    {
        return node switch
        {
            VariableDeclaratorSyntax { Parent: VariableDeclarationSyntax { Variables.Count: 1, Parent: BaseFieldDeclarationSyntax field } } => field,
            VariableDeclaratorSyntax declarator => declarator,
            EnumMemberDeclarationSyntax member => member,
            MemberDeclarationSyntax member => member,
            _ => node.FirstAncestorOrSelf<MemberDeclarationSyntax>(),
        };
    }

    private static SyntaxNode RemoveNodes(SyntaxNode root, List<SyntaxNode> nodes)
    {
        List<BaseNamespaceDeclarationSyntax> namespaces = [.. nodes.SelectMany(n => n.Ancestors().OfType<BaseNamespaceDeclarationSyntax>()).Distinct()];
        root = root.TrackNodes(nodes.Concat(namespaces));
        foreach (SyntaxNode original in nodes.OrderByDescending(n => n.SpanStart))
        {
            root = RemoveNode(root, root.GetCurrentNode(original)!);
        }

        foreach (BaseNamespaceDeclarationSyntax original in namespaces.OrderByDescending(n => n.SpanStart))
        {
            if (root.GetCurrentNode(original) is NamespaceDeclarationSyntax { Members.Count: 0, Usings.Count: 0 } empty && !HasInactiveCode(empty)
                && DeclaresAnything(root.RemoveNode(empty, SyntaxRemoveOptions.KeepNoTrivia)!))
            {
                root = RemoveNode(root, empty);
            }
        }

        return root;
    }

    /// <summary>
    /// Removes a declaration with its leading comments and trailing line break. Directives before it stay; so does the
    /// blank-line layout: no blank line is left right after an opening brace or at the start of the file.
    /// </summary>
    private static SyntaxNode RemoveNode(SyntaxNode root, SyntaxNode node)
    {
        if (node is VariableDeclaratorSyntax or EnumMemberDeclarationSyntax)
        {
            return root.RemoveNode(node, SyntaxRemoveOptions.KeepNoTrivia)!;
        }

        SyntaxTriviaList leading = node.GetLeadingTrivia();
        int lastDirective = -1;
        for (int index = 0; index < leading.Count; index++)
        {
            if (leading[index].IsDirective)
            {
                lastDirective = index;
            }
        }

        List<SyntaxTrivia> kept = [.. leading.Take(lastDirective + 1)];
        SyntaxToken previous = node.GetFirstToken().GetPreviousToken();
        bool atBlockStart = previous.IsKind(SyntaxKind.None) || previous.IsKind(SyntaxKind.OpenBraceToken) || previous.IsKind(SyntaxKind.SemicolonToken) && previous.Parent is FileScopedNamespaceDeclarationSyntax;
        int fullStart = node.FullSpan.Start;
        root = root.RemoveNode(node, SyntaxRemoveOptions.KeepNoTrivia)!;

        SyntaxToken next = root.FindToken(Math.Min(fullStart, root.FullSpan.End));
        if (next.FullSpan.Start != fullStart && !next.IsKind(SyntaxKind.EndOfFileToken))
        {
            return root;
        }

        IEnumerable<SyntaxTrivia> nextLeading = next.LeadingTrivia;
        if (kept.Count == 0 && atBlockStart)
        {
            nextLeading = SourceEdits.SkipBlankLines(next.LeadingTrivia);
        }

        return root.ReplaceToken(next, next.WithLeadingTrivia(kept.Concat(nextLeading)));
    }


    /// <summary>
    /// Whether a file still declares a type, a delegate, top-level code, assembly attributes, a global using or an extern
    /// alias, or has code in an inactive <c>#if</c> branch (compiled under other defines, such as a platform's).
    /// </summary>
    private static bool DeclaresAnything(SyntaxNode root)
    {
        if (root is CompilationUnitSyntax unit
            && (unit.AttributeLists.Count > 0 || unit.Externs.Count > 0 || unit.Usings.Any(u => !u.GlobalKeyword.IsKind(SyntaxKind.None))))
        {
            return true;
        }

        return HasInactiveCode(root)
            || root.DescendantNodes(n => n is CompilationUnitSyntax or BaseNamespaceDeclarationSyntax)
                .OfType<MemberDeclarationSyntax>()
                .Any(m => m is not BaseNamespaceDeclarationSyntax);
    }

    private static bool HasInactiveCode(SyntaxNode node) =>
        node.DescendantTrivia(descendIntoTrivia: true).Any(t => t.IsKind(SyntaxKind.DisabledTextTrivia) && !string.IsNullOrWhiteSpace(t.ToString()));
}
