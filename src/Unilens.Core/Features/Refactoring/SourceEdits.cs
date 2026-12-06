using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace Unilens.Features.Refactoring;

/// <summary>Small text edits in the style of the surrounding code: attributes before a declaration and a using directive.</summary>
public static class SourceEdits
{
    /// <summary>The line break the text mostly uses (<c>\r\n</c> or <c>\n</c>).</summary>
    public static string GetLineBreak(SourceText text)
    {
        foreach (TextLine line in text.Lines)
        {
            int breakLength = line.EndIncludingLineBreak - line.End;
            if (breakLength > 0)
            {
                return text.ToString(TextSpan.FromBounds(line.End, line.EndIncludingLineBreak));
            }
        }

        return "\n";
    }

    /// <summary>The whitespace between the start of the line and <paramref name="position"/>.</summary>
    public static string GetIndentation(SourceText text, int position)
    {
        TextLine line = text.Lines.GetLineFromPosition(position);
        int end = line.Start;
        while (end < position && end < line.End && text[end] is ' ' or '\t')
        {
            end++;
        }

        return text.ToString(TextSpan.FromBounds(line.Start, end));
    }

    /// <summary>
    /// Inserts <paramref name="attributeList"/> (<c>[Name(...)]</c>) as the last attribute list of
    /// <paramref name="declaration"/>: on the line of the existing attribute lists when they share the line with the
    /// declaration, otherwise on a line of its own.
    /// </summary>
    public static TextChange InsertAttributeList(SourceText text, MemberDeclarationSyntax declaration, string attributeList)
    {
        string lineBreak = GetLineBreak(text);
        SyntaxList<AttributeListSyntax> lists = declaration.AttributeLists;
        if (lists.Count == 0)
        {
            int start = declaration.SpanStart;
            return new TextChange(new TextSpan(start, 0), attributeList + lineBreak + GetIndentation(text, start));
        }

        AttributeListSyntax last = lists[^1];
        SyntaxToken next = last.GetLastToken().GetNextToken();
        bool sameLine = text.Lines.GetLineFromPosition(last.Span.End).LineNumber == text.Lines.GetLineFromPosition(next.SpanStart).LineNumber;
        return sameLine
            ? new TextChange(new TextSpan(last.Span.End, 0), " " + attributeList)
            : new TextChange(new TextSpan(last.Span.End, 0), lineBreak + GetIndentation(text, last.SpanStart) + attributeList);
    }

    /// <summary>
    /// A using directive for <paramref name="namespaceName"/> where the file keeps its usings (the compilation unit, or
    /// the namespace that holds them), at its sorted place when the usings are sorted, otherwise after them. Never inside
    /// an <c>#if</c> branch that does not also hold <paramref name="position"/>: a using under <c>#if UNITY_EDITOR</c>
    /// would be missing from player builds. <c>null</c> when the file already has it.
    /// </summary>
    public static TextChange? AddUsing(SourceText text, CompilationUnitSyntax root, int position, string namespaceName, bool systemFirst)
    {
        SyntaxList<UsingDirectiveSyntax> usings = FindUsingContainer(root, position);
        if (usings.Any(u => u.Alias is null && u.StaticKeyword.IsKind(SyntaxKind.None) && u.Name?.ToString() == namespaceName))
        {
            return null;
        }

        string lineBreak = GetLineBreak(text);
        string directive = $"using {namespaceName};";
        ConditionalBranches branches = new(root, position);
        List<UsingDirectiveSyntax> regular = [.. usings.Where(u => IsRegular(u) && branches.Holds(u.SpanStart))];
        if (usings.Count == 0)
        {
            int start = root.AttributeLists.FirstOrDefault()?.SpanStart ?? root.Members.FirstOrDefault()?.SpanStart ?? root.FullSpan.End;
            return new TextChange(new TextSpan(start, 0), directive + lineBreak + lineBreak);
        }

        if (regular.Count == 0)
        {
            int start = GetLineInsertPosition(text, usings[0]);
            return new TextChange(new TextSpan(start, 0), GetIndentation(text, usings[0].SpanStart) + directive + lineBreak);
        }

        bool sorted = regular.Zip(regular.Skip(1)).All(pair => CompareNamespaces(pair.First.Name!.ToString(), pair.Second.Name!.ToString(), systemFirst) <= 0);
        UsingDirectiveSyntax? before = sorted
            ? regular.FirstOrDefault(u => CompareNamespaces(namespaceName, u.Name!.ToString(), systemFirst) < 0)
            : null;
        if (before is not null)
        {
            // The comments before a using belong to it, but an #endif before it closes a branch the using is not in.
            int start = GetLineInsertPosition(text, before);
            if (!branches.Holds(start))
            {
                start = text.Lines.GetLineFromPosition(before.SpanStart).Start;
            }

            return new TextChange(new TextSpan(start, 0), GetIndentation(text, before.SpanStart) + directive + lineBreak);
        }

        UsingDirectiveSyntax last = regular[^1];
        TextLine line = text.Lines.GetLineFromPosition(last.Span.End);
        string prefix = line.EndIncludingLineBreak == line.End ? lineBreak : string.Empty;
        return new TextChange(new TextSpan(line.EndIncludingLineBreak, 0), prefix + GetIndentation(text, last.SpanStart) + directive + lineBreak);
    }

    /// <summary>
    /// Orders namespaces as Visual Studio sorts usings: <c>System</c> namespaces first when
    /// <paramref name="systemFirst"/>, then segment by segment ignoring case.
    /// </summary>
    public static int CompareNamespaces(string left, string right, bool systemFirst)
    {
        if (systemFirst)
        {
            bool leftSystem = IsSystem(left);
            if (leftSystem != IsSystem(right))
            {
                return leftSystem ? -1 : 1;
            }
        }

        string[] leftParts = left.Split('.');
        string[] rightParts = right.Split('.');
        for (int index = 0; index < Math.Min(leftParts.Length, rightParts.Length); index++)
        {
            int order = StringComparer.OrdinalIgnoreCase.Compare(leftParts[index], rightParts[index]);
            if (order == 0)
            {
                order = StringComparer.Ordinal.Compare(leftParts[index], rightParts[index]);
            }

            if (order != 0)
            {
                return order;
            }
        }

        return leftParts.Length.CompareTo(rightParts.Length);
    }

    /// <summary>Whether <c>dotnet_sort_system_directives_first</c> is on (the default) in the given editorconfig options.</summary>
    public static bool SortSystemFirst(IReadOnlyDictionary<string, string> options) =>
        !options.TryGetValue("dotnet_sort_system_directives_first", out string? value)
        || !value.Trim().StartsWith("false", StringComparison.OrdinalIgnoreCase);

    /// <summary>Trivia without the blank lines it starts with (comments and what follows them stay).</summary>
    public static IEnumerable<SyntaxTrivia> SkipBlankLines(SyntaxTriviaList trivia)
    {
        int start = 0;
        for (int index = 0; index < trivia.Count; index++)
        {
            if (trivia[index].IsKind(SyntaxKind.EndOfLineTrivia))
            {
                start = index + 1;
            }
            else if (!trivia[index].IsKind(SyntaxKind.WhitespaceTrivia))
            {
                break;
            }
        }

        return trivia.Skip(start);
    }

    private static bool IsSystem(string name) => name == "System" || name.StartsWith("System.", StringComparison.Ordinal);

    private static bool IsRegular(UsingDirectiveSyntax directive) =>
        directive.Alias is null && directive.StaticKeyword.IsKind(SyntaxKind.None) && directive.GlobalKeyword.IsKind(SyntaxKind.None) && directive.Name is not null;

    /// <summary>The usings of the compilation unit when it has any, otherwise those of the innermost namespace around <paramref name="position"/> that has some.</summary>
    private static SyntaxList<UsingDirectiveSyntax> FindUsingContainer(CompilationUnitSyntax root, int position)
    {
        if (root.Usings.Any(u => u.GlobalKeyword.IsKind(SyntaxKind.None)))
        {
            return root.Usings;
        }

        SyntaxNode? node = root.FindToken(position).Parent;
        foreach (BaseNamespaceDeclarationSyntax namespaceDeclaration in node?.AncestorsAndSelf().OfType<BaseNamespaceDeclarationSyntax>() ?? [])
        {
            if (namespaceDeclaration.Usings.Count > 0)
            {
                return namespaceDeclaration.Usings;
            }
        }

        return root.Usings;
    }

    /// <summary>The start of the first line of a directive that belongs to it: its comments, not the blank lines before them.</summary>
    private static int GetLineInsertPosition(SourceText text, UsingDirectiveSyntax directive)
    {
        foreach (SyntaxTrivia trivia in directive.GetLeadingTrivia())
        {
            if (!trivia.IsKind(SyntaxKind.WhitespaceTrivia) && !trivia.IsKind(SyntaxKind.EndOfLineTrivia))
            {
                return text.Lines.GetLineFromPosition(trivia.SpanStart).Start;
            }
        }

        return text.Lines.GetLineFromPosition(directive.SpanStart).Start;
    }

    /// <summary>
    /// The <c>#if</c>/<c>#elif</c>/<c>#else</c> branches around a reference position, to tell whether another position
    /// lies only in branches that hold the reference position too (so code there is compiled exactly when it is).
    /// </summary>
    private sealed class ConditionalBranches
    {
        private readonly List<DirectiveTriviaSyntax> _directives;
        private readonly List<int> _reference;

        public ConditionalBranches(SyntaxNode root, int position)
        {
            _directives = [.. root.DescendantTrivia(descendIntoTrivia: true)
                .Where(t => t.IsDirective)
                .Select(t => t.GetStructure())
                .OfType<DirectiveTriviaSyntax>()
                .Where(d => d is IfDirectiveTriviaSyntax or ElifDirectiveTriviaSyntax or ElseDirectiveTriviaSyntax or EndIfDirectiveTriviaSyntax)
                .OrderBy(d => d.SpanStart)];
            _reference = OpenAt(position);
        }

        /// <summary>Whether every branch open at <paramref name="position"/> also holds the reference position.</summary>
        public bool Holds(int position)
        {
            List<int> open = OpenAt(position);
            return open.Count <= _reference.Count && open.SequenceEqual(_reference.Take(open.Count));
        }

        // The starts of the branch directives open at the position, outermost first.
        private List<int> OpenAt(int position)
        {
            List<int> open = [];
            foreach (DirectiveTriviaSyntax directive in _directives)
            {
                if (directive.SpanStart >= position)
                {
                    break;
                }

                switch (directive)
                {
                    case IfDirectiveTriviaSyntax:
                        open.Add(directive.SpanStart);
                        break;
                    case EndIfDirectiveTriviaSyntax when open.Count > 0:
                        open.RemoveAt(open.Count - 1);
                        break;
                    case ElifDirectiveTriviaSyntax or ElseDirectiveTriviaSyntax when open.Count > 0:
                        open[^1] = directive.SpanStart;
                        break;
                }
            }

            return open;
        }
    }
}
