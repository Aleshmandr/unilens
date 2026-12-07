using System.Collections.Immutable;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Unilens.Features.Diagnostics;

/// <summary>
/// The lines of files in <c>#if</c> branches that the symbols of their projects switch off, such as <c>#if UNITY_IOS</c>
/// while Unity's build target is Android: the compiler skips them, so no diagnostic covers them. Counted are only the
/// branches that other symbols switch on; a branch of another Unity version (<c>#if !UNITY_2021_1_OR_NEWER</c>) or of
/// <c>#if false</c> is not.
/// </summary>
/// <param name="Lines">How many lines the compiler skips in those branches.</param>
/// <param name="Switches">
/// For the branches, in the order of the files, the fewest changes of symbols under which each is compiled (the branch its
/// <c>#if</c> takes, inside the branches taken of the <c>#if</c>s around it), in the form <c>defines</c> takes:
/// <c>UNITY_IOS</c> to define a symbol, <c>!UNITY_EDITOR</c> to leave one out. Without repeats.
/// </param>
internal sealed partial record InactiveBranches(int Lines, ImmutableArray<ImmutableArray<string>> Switches)
{
    // A chain with more symbols is not searched: its branches are not counted.
    private const int MaxSymbols = 8;

    // The most symbols changed at once to switch one branch on.
    private const int MaxChanges = 3;

    /// <summary>
    /// The inactive branches of <paramref name="documents"/> that other symbols switch on, or <c>null</c> when there is
    /// none. <paramref name="fixedSymbols"/> are not changed: the symbols a request already defines or leaves out.
    /// </summary>
    public static async Task<InactiveBranches?> FindAsync(IEnumerable<Document> documents, IReadOnlySet<string> fixedSymbols, CancellationToken cancellationToken)
    {
        int lines = 0;
        List<ImmutableArray<string>> switches = [];
        foreach (Document document in documents)
        {
            if (await document.GetSyntaxTreeAsync(cancellationToken).ConfigureAwait(false) is not { } tree)
            {
                continue;
            }

            SyntaxNode root = await tree.GetRootAsync(cancellationToken).ConfigureAwait(false);
            HashSet<string> defined = new(tree.Options.PreprocessorSymbolNames, StringComparer.Ordinal);

            // The changes that switch on the inactive branch the compiler is in, or null outside one, or in one that no
            // change switches on.
            ImmutableArray<string>? current = null;

            // The branch of every #if the code at this point is in, outermost first.
            List<BranchingDirectiveTriviaSyntax> open = [];
            foreach (SyntaxTrivia trivia in root.DescendantTrivia(descendIntoTrivia: true))
            {
                if (trivia.IsKind(SyntaxKind.DisabledTextTrivia))
                {
                    if (current is not null)
                    {
                        FileLinePositionSpan span = tree.GetLineSpan(trivia.Span, cancellationToken);
                        lines += span.EndLinePosition.Line - span.StartLinePosition.Line + (span.EndLinePosition.Character > 0 ? 1 : 0);
                    }
                }
                else if (trivia.GetStructure() is DirectiveTriviaSyntax { IsActive: true } directive)
                {
                    // Directives inside a skipped branch are not active and leave it as it is.
                    switch (directive)
                    {
                        case IfDirectiveTriviaSyntax start:
                            open.Add(start);
                            break;
                        case BranchingDirectiveTriviaSyntax next when open.Count > 0:
                            open[^1] = next;
                            break;
                        case EndIfDirectiveTriviaSyntax when open.Count > 0:
                            open.RemoveAt(open.Count - 1);
                            break;
                    }

                    // Active code holds only branches that were taken: those around this one.
                    current = directive is BranchingDirectiveTriviaSyntax { BranchTaken: false } branch
                        ? FindSwitch(branch, open.Take(open.Count - 1), defined, fixedSymbols)
                        : null;
                    if (current is { } changes && !switches.Any(s => s.SequenceEqual(changes)))
                    {
                        switches.Add(changes);
                    }
                }
            }
        }

        return lines == 0 ? null : new InactiveBranches(lines, [.. switches]);
    }

    /// <summary>
    /// The fewest changes of symbols under which <paramref name="branch"/> is compiled: the branch its <c>#if</c> takes
    /// (every condition before it false, its own true), while each of <paramref name="enclosing"/> stays the branch its
    /// own <c>#if</c> takes. Searched among the symbols of those conditions, at most <see cref="MaxChanges"/> at once;
    /// <c>null</c> when none switches it on, or when the conditions do not evaluate as the compiler did (a
    /// <c>#define</c> in the file).
    /// </summary>
    private static ImmutableArray<string>? FindSwitch(
        BranchingDirectiveTriviaSyntax branch,
        IEnumerable<BranchingDirectiveTriviaSyntax> enclosing,
        IReadOnlySet<string> defined,
        IReadOnlySet<string> fixedSymbols)
    {
        // Every chain must take its last branch: those around the branch first, its own last.
        List<List<ExpressionSyntax?>> chains = [.. enclosing.Select(ChainOf), ChainOf(branch)];
        List<string> symbols = [.. chains.SelectMany(c => c).OfType<ExpressionSyntax>()
            .SelectMany(c => c.DescendantNodesAndSelf().OfType<IdentifierNameSyntax>())
            .Select(i => i.Identifier.ValueText)
            .Where(s => !fixedSymbols.Contains(s) && !UnityVersion().IsMatch(s))
            .Distinct(StringComparer.Ordinal)];
        if (symbols.Count == 0 || symbols.Count > MaxSymbols
            || chains.Take(chains.Count - 1).Any(c => IsTaken(c, defined.Contains) != true) || IsTaken(chains[^1], defined.Contains) != false)
        {
            return null;
        }

        for (int size = 1; size <= Math.Min(MaxChanges, symbols.Count); size++)
        {
            foreach (IReadOnlyList<string> changed in Combinations(symbols, size))
            {
                bool IsDefined(string symbol) => defined.Contains(symbol) != changed.Contains(symbol);
                if (chains.All(c => IsTaken(c, IsDefined) == true))
                {
                    return [.. changed.Select(s => defined.Contains(s) ? "!" + s : s)];
                }
            }
        }

        return null;
    }

    /// <summary>The conditions of <paramref name="branch"/>'s <c>#if</c> up to its own; <c>null</c> for an <c>#else</c>.</summary>
    private static List<ExpressionSyntax?> ChainOf(BranchingDirectiveTriviaSyntax branch)
    {
        List<ExpressionSyntax?> chain = [];
        foreach (DirectiveTriviaSyntax directive in branch.GetRelatedDirectives().Where(d => d.SpanStart <= branch.SpanStart))
        {
            switch (directive)
            {
                case ConditionalDirectiveTriviaSyntax conditional:
                    chain.Add(conditional.Condition);
                    break;
                case ElseDirectiveTriviaSyntax:
                    // An #else is true once every condition before it is false.
                    chain.Add(null);
                    break;
            }
        }

        return chain;
    }

    /// <summary>Whether the last branch of <paramref name="chain"/> is taken; <c>null</c> when a condition cannot be evaluated.</summary>
    private static bool? IsTaken(List<ExpressionSyntax?> chain, Func<string, bool> isDefined)
    {
        for (int i = 0; i < chain.Count; i++)
        {
            bool? value = chain[i] is { } condition ? Evaluate(condition, isDefined) : true;
            if (value is null)
            {
                return null;
            }

            if (i < chain.Count - 1 ? value.Value : !value.Value)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>The value of a preprocessor condition; <c>null</c> for an expression the preprocessor does not allow.</summary>
    private static bool? Evaluate(ExpressionSyntax expression, Func<string, bool> isDefined)
    {
        switch (expression)
        {
            case IdentifierNameSyntax identifier:
                return isDefined(identifier.Identifier.ValueText);
            case LiteralExpressionSyntax literal when literal.IsKind(SyntaxKind.TrueLiteralExpression):
                return true;
            case LiteralExpressionSyntax literal when literal.IsKind(SyntaxKind.FalseLiteralExpression):
                return false;
            case ParenthesizedExpressionSyntax parenthesized:
                return Evaluate(parenthesized.Expression, isDefined);
            case PrefixUnaryExpressionSyntax unary when unary.IsKind(SyntaxKind.LogicalNotExpression):
                return !Evaluate(unary.Operand, isDefined);
            case BinaryExpressionSyntax binary:
                bool? left = Evaluate(binary.Left, isDefined);
                bool? right = Evaluate(binary.Right, isDefined);
                if (left is null || right is null)
                {
                    return null;
                }

                return binary.Kind() switch
                {
                    SyntaxKind.LogicalAndExpression => left.Value && right.Value,
                    SyntaxKind.LogicalOrExpression => left.Value || right.Value,
                    SyntaxKind.EqualsExpression => left.Value == right.Value,
                    SyntaxKind.NotEqualsExpression => left.Value != right.Value,
                    _ => null,
                };
            default:
                return null;
        }
    }

    /// <summary>The subsets of <paramref name="items"/> with <paramref name="size"/> elements, in their order.</summary>
    private static IEnumerable<IReadOnlyList<string>> Combinations(IReadOnlyList<string> items, int size, int start = 0)
    {
        if (size == 0)
        {
            yield return [];
            yield break;
        }

        for (int i = start; i <= items.Count - size; i++)
        {
            foreach (IReadOnlyList<string> rest in Combinations(items, size - 1, i + 1))
            {
                yield return [items[i], .. rest];
            }
        }
    }

    // Unity's version symbols (UNITY_6000_0, UNITY_2021_1_OR_NEWER): defines cannot stand for another editor version.
    [GeneratedRegex(@"^UNITY_\d")]
    private static partial Regex UnityVersion();
}
