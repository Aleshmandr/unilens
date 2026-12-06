using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Unilens.Features.Refactoring;

/// <summary>A name that a rename makes refer to something else, without a compiler error (hiding or shadowing).</summary>
/// <param name="Location">Where, in the renamed solution.</param>
/// <param name="Before">What the name referred to before.</param>
/// <param name="After">What it refers to after the rename, or <c>null</c>.</param>
public sealed record ChangedBinding(Location Location, string Before, string? After);

/// <summary>
/// The second conflict check of a rename: identifiers that already had the new name must refer to the same symbol after
/// the rename. A renamed local that starts hiding a field compiles, but changes what the code does.
/// </summary>
public static class RenameBindingCheck
{
    /// <summary>
    /// Identifiers named <paramref name="newName"/> that existed before the rename and now refer to something else.
    /// A rename replaces identifiers one for one, so the tokens of the old and new document align by index; a document
    /// whose token count changed is skipped.
    /// </summary>
    public static async Task<ImmutableArray<ChangedBinding>> FindAsync(
        Solution before,
        Solution after,
        IEnumerable<DocumentId> documentIds,
        string newName,
        CancellationToken cancellationToken)
    {
        List<ChangedBinding> found = [];
        foreach (DocumentId id in documentIds.Distinct())
        {
            if (before.GetDocument(id) is not { } oldDocument || after.GetDocument(id) is not { } newDocument
                || await oldDocument.GetSyntaxRootAsync(cancellationToken).ConfigureAwait(false) is not { } oldRoot
                || await newDocument.GetSyntaxRootAsync(cancellationToken).ConfigureAwait(false) is not { } newRoot)
            {
                continue;
            }

            List<SyntaxToken> oldTokens = [.. oldRoot.DescendantTokens()];
            List<SyntaxToken> newTokens = [.. newRoot.DescendantTokens()];
            if (oldTokens.Count != newTokens.Count)
            {
                continue;
            }

            SemanticModel? oldModel = null;
            SemanticModel? newModel = null;
            for (int index = 0; index < newTokens.Count; index++)
            {
                SyntaxToken token = newTokens[index];
                if (!token.IsKind(SyntaxKind.IdentifierToken) || token.ValueText != newName || oldTokens[index].ValueText != newName)
                {
                    continue;
                }

                oldModel ??= await oldDocument.GetSemanticModelAsync(cancellationToken).ConfigureAwait(false);
                newModel ??= await newDocument.GetSemanticModelAsync(cancellationToken).ConfigureAwait(false);
                string? oldKey = GetKey(Bind(oldModel!, oldTokens[index], cancellationToken));
                string? newKey = GetKey(Bind(newModel!, token, cancellationToken));
                if (oldKey is not null && !string.Equals(oldKey, newKey, StringComparison.Ordinal))
                {
                    found.Add(new ChangedBinding(token.GetLocation(), oldKey, newKey));
                }
            }
        }

        return [.. found];
    }

    private static ISymbol? Bind(SemanticModel model, SyntaxToken token, CancellationToken cancellationToken)
    {
        SyntaxNode? node = token.Parent;
        if (node is null)
        {
            return null;
        }

        ISymbol? declared = model.GetDeclaredSymbol(node, cancellationToken);
        if (declared is not null && declared.Name == token.ValueText)
        {
            return declared;
        }

        SymbolInfo info = model.GetSymbolInfo(node, cancellationToken);
        return info.Symbol ?? info.CandidateSymbols.FirstOrDefault();
    }

    private static string? GetKey(ISymbol? symbol)
    {
        if (symbol is null)
        {
            return null;
        }

        symbol = symbol.OriginalDefinition;
        return symbol.GetDocumentationCommentId()
            ?? $"{symbol.Kind.ToString().ToLowerInvariant()} {symbol.Name} in {symbol.ContainingSymbol?.GetDocumentationCommentId() ?? symbol.ContainingSymbol?.Name}";
    }
}
