using System.Collections.Concurrent;
using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Formatting;
using Microsoft.CodeAnalysis.Text;
using Unilens.Features.Refactoring;
using Unilens.Output;
using Unilens.Workspace;

namespace Unilens.Features.Formatting;

/// <summary>Options of <see cref="OrganizeUsingsService.OrganizeAsync"/>.</summary>
/// <param name="RemoveUnused">Remove using directives the compiler reports as unnecessary (CS8019) or duplicated (CS0105).</param>
/// <param name="Sort">Sort the usings as <c>.editorconfig</c> says (<c>dotnet_sort_system_directives_first</c>, <c>dotnet_separate_import_directive_groups</c>).</param>
/// <param name="Preview">Describe the change without writing it.</param>
public sealed record OrganizeUsingsOptions(bool RemoveUnused = true, bool Sort = true, bool Preview = false);

/// <summary>
/// Removes unnecessary using directives and sorts the rest, keeping where the file puts them (top of the file or inside
/// a namespace), their comments and their blank-line groups. A using is removed only when it is unnecessary in every
/// project that compiles the file and no code in an inactive <c>#if</c> branch names something it imports.
/// </summary>
public sealed class OrganizeUsingsService
{
    private readonly ProjectSession _session;

    public OrganizeUsingsService(ProjectSession session)
    {
        _session = session;
    }

    /// <summary>Organizes the usings of the selected files or project and returns the report.</summary>
    public async Task<string> OrganizeAsync(
        Solution solution,
        IReadOnlyList<string> files,
        string? project,
        OrganizeUsingsOptions options,
        CancellationToken cancellationToken)
    {
        DocumentSelection selection = DocumentSelection.Select(_session, solution, files, project);
        if (selection.Documents.IsEmpty)
        {
            return selection.Problems.IsEmpty ? "Give a file, files or a project." : string.Join("\n", selection.Problems);
        }

        if (!options.RemoveUnused && !options.Sort)
        {
            return "Nothing to do: both removeUnused and sort are false.";
        }

        ConcurrentBag<(Document Document, SourceText Text, int Removed, ImmutableArray<string> Kept)> results = [];
        ParallelOptions parallel = new() { CancellationToken = cancellationToken, MaxDegreeOfParallelism = Environment.ProcessorCount };
        await Parallel.ForEachAsync(selection.Documents, parallel, async (document, token) =>
        {
            results.Add(await OrganizeDocumentAsync(solution, document, options, token).ConfigureAwait(false));
        }).ConfigureAwait(false);

        Solution newSolution = solution;
        foreach ((Document document, SourceText text, _, _) in results)
        {
            newSolution = newSolution.WithDocumentText(solution.GetDocumentIdsWithFilePath(document.FilePath), text, PreservationMode.PreserveIdentity);
        }

        RefactoringPlan plan = new($"organize usings in {RefactoringCommit.Count(selection.Documents.Length, "file")}") { CountLines = true };
        int removed = results.Sum(r => r.Removed);
        if (options.RemoveUnused)
        {
            plan.Notes.Add($"Unused usings removed: {removed}.");
        }

        TextReport kept = new(_session);
        List<(Document Document, SourceText Text, int Removed, ImmutableArray<string> Kept)> withKept = [.. results.Where(r => !r.Kept.IsEmpty).OrderBy(r => r.Document.FilePath, StringComparer.Ordinal)];
        kept.List(withKept, 20, (r, item) => r.Line($"  {_session.ToRelativePath(item.Document.FilePath!)}: {string.Join(", ", item.Kept)}"));
        if (!kept.IsEmpty)
        {
            plan.Notes.Add("Kept because code in an inactive #if branch may use them:\n" + kept);
        }

        plan.Notes.AddRange(selection.Problems.Select(p => "Skipped " + p));
        return await RefactoringCommit.RunAsync(_session, solution, newSolution, plan, options.Preview, cancellationToken).ConfigureAwait(false);
    }

    private async Task<(Document Document, SourceText Text, int Removed, ImmutableArray<string> Kept)> OrganizeDocumentAsync(
        Solution solution,
        Document document,
        OrganizeUsingsOptions options,
        CancellationToken cancellationToken)
    {
        CompilationUnitSyntax root = (CompilationUnitSyntax)(await document.GetSyntaxRootAsync(cancellationToken).ConfigureAwait(false))!;
        Document current = document;
        int removed = 0;
        ImmutableArray<string> kept = [];
        if (options.RemoveUnused)
        {
            List<UsingDirectiveSyntax> unnecessary = await FindUnnecessaryAsync(solution, document, root, cancellationToken).ConfigureAwait(false);
            (unnecessary, kept) = await KeepUsingsOfInactiveCodeAsync(document, root, unnecessary, cancellationToken).ConfigureAwait(false);
            if (unnecessary.Count > 0)
            {
                current = current.WithSyntaxRoot(RemoveUsings(root, unnecessary));
                removed = unnecessary.Count;
            }
        }

        if (!options.Sort)
        {
            return (document, await current.GetTextAsync(cancellationToken).ConfigureAwait(false), removed, kept);
        }

        IReadOnlyDictionary<string, string> editorConfig = _session.GetEditorConfigOptions(document.FilePath!);
        CompilationUnitSyntax before = (CompilationUnitSyntax)(await current.GetSyntaxRootAsync(cancellationToken).ConfigureAwait(false))!;
        current = await Formatter.OrganizeImportsAsync(current, cancellationToken).ConfigureAwait(false);
        if (!editorConfig.ContainsKey("dotnet_separate_import_directive_groups"))
        {
            CompilationUnitSyntax after = (CompilationUnitSyntax)(await current.GetSyntaxRootAsync(cancellationToken).ConfigureAwait(false))!;
            current = current.WithSyntaxRoot(RestoreGroups(before, after));
        }

        // The blank lines between groups come from the formatter's new-line option.
        SourceText text = FormatterLineEndings.Match(
            await document.GetTextAsync(cancellationToken).ConfigureAwait(false),
            await current.GetTextAsync(cancellationToken).ConfigureAwait(false),
            editorConfig);
        return (document, text, removed, kept);
    }

    /// <summary>The usings the compiler reports as unnecessary or duplicated in every project that compiles the file.</summary>
    private static async Task<List<UsingDirectiveSyntax>> FindUnnecessaryAsync(Solution solution, Document document, CompilationUnitSyntax root, CancellationToken cancellationToken)
    {
        HashSet<TextSpan>? common = null;
        foreach (DocumentId id in solution.GetDocumentIdsWithFilePath(document.FilePath))
        {
            if (solution.GetDocument(id) is not { } linked || await linked.GetSemanticModelAsync(cancellationToken).ConfigureAwait(false) is not { } model)
            {
                continue;
            }

            HashSet<TextSpan> spans = [.. model.GetDiagnostics(cancellationToken: cancellationToken)
                .Where(d => d.Id is "CS8019" or "CS0105")
                .Select(d => root.FindNode(d.Location.SourceSpan).FirstAncestorOrSelf<UsingDirectiveSyntax>())
                .OfType<UsingDirectiveSyntax>()
                .Select(u => u.Span)];
            if (common is null)
            {
                common = spans;
            }
            else
            {
                common.IntersectWith(spans);
            }
        }

        return common is null ? [] : [.. root.DescendantNodes().OfType<UsingDirectiveSyntax>().Where(u => common.Contains(u.Span))];
    }

    /// <summary>
    /// Code in an inactive <c>#if</c> branch is not compiled, so the compiler cannot see that it needs a using: keep a
    /// using when such code names a type of its namespace (or a member of a static using, or its alias).
    /// </summary>
    private static async Task<(List<UsingDirectiveSyntax> Remove, ImmutableArray<string> Kept)> KeepUsingsOfInactiveCodeAsync(
        Document document,
        CompilationUnitSyntax root,
        List<UsingDirectiveSyntax> unnecessary,
        CancellationToken cancellationToken)
    {
        if (unnecessary.Count == 0)
        {
            return (unnecessary, []);
        }

        HashSet<string> identifiers = [.. root.DescendantTrivia()
            .Where(t => t.IsKind(SyntaxKind.DisabledTextTrivia))
            .SelectMany(t => SyntaxFactory.ParseTokens(t.ToString()))
            .Where(t => t.IsKind(SyntaxKind.IdentifierToken))
            // [DllImport] names DllImportAttribute.
            .SelectMany(t => new[] { t.ValueText, t.ValueText + "Attribute" })];
        if (identifiers.Count == 0)
        {
            return (unnecessary, []);
        }

        SemanticModel model = (await document.GetSemanticModelAsync(cancellationToken).ConfigureAwait(false))!;
        List<UsingDirectiveSyntax> remove = [];
        List<string> kept = [];
        foreach (UsingDirectiveSyntax directive in unnecessary)
        {
            bool used = directive.Alias is { } alias
                ? identifiers.Contains(alias.Name.Identifier.ValueText)
                : directive.Name is not null && model.GetSymbolInfo(directive.Name, cancellationToken).Symbol switch
                {
                    INamespaceSymbol ns => ns.GetTypeMembers().Any(t => identifiers.Contains(t.Name) || (t.IsStatic && t.MemberNames.Any(identifiers.Contains))),
                    INamedTypeSymbol type => type.MemberNames.Any(identifiers.Contains),
                    _ => false,
                };
            if (used)
            {
                kept.Add(directive.Name?.ToString() ?? directive.ToString());
            }
            else
            {
                remove.Add(directive);
            }
        }

        return (remove, [.. kept]);
    }

    /// <summary>
    /// Removes using directives with their line. Comments and directives above a removed using stay, and no blank line
    /// is left at the top of the file or of a namespace that has no usings left.
    /// </summary>
    private static CompilationUnitSyntax RemoveUsings(CompilationUnitSyntax root, List<UsingDirectiveSyntax> usings)
    {
        List<SyntaxNode> containers = [.. usings.Select(u => u.Parent!).Distinct()];
        CompilationUnitSyntax current = root.TrackNodes(usings.Cast<SyntaxNode>().Concat(containers));
        foreach (UsingDirectiveSyntax original in usings.OrderByDescending(u => u.SpanStart))
        {
            UsingDirectiveSyntax node = current.GetCurrentNode(original)!;
            SyntaxTriviaList leading = node.GetLeadingTrivia();
            int lastContent = -1;
            for (int index = 0; index < leading.Count; index++)
            {
                if (!leading[index].IsKind(SyntaxKind.WhitespaceTrivia) && !leading[index].IsKind(SyntaxKind.EndOfLineTrivia))
                {
                    lastContent = index;
                }
            }

            List<SyntaxTrivia> kept = [.. leading.Take(lastContent + 1)];
            if (lastContent >= 0 && lastContent + 1 < leading.Count && leading[lastContent + 1].IsKind(SyntaxKind.EndOfLineTrivia))
            {
                kept.Add(leading[lastContent + 1]);
            }

            int fullStart = node.FullSpan.Start;
            current = current.RemoveNode(node, SyntaxRemoveOptions.KeepNoTrivia)!;
            if (kept.Count > 0)
            {
                SyntaxToken next = current.FindToken(fullStart);
                current = current.ReplaceToken(next, next.WithLeadingTrivia(kept.Concat(next.LeadingTrivia)));
            }
        }

        foreach (SyntaxNode original in containers)
        {
            SyntaxNode? container = current.GetCurrentNode(original);
            SyntaxList<UsingDirectiveSyntax> remaining = container switch
            {
                CompilationUnitSyntax unit => unit.Usings,
                BaseNamespaceDeclarationSyntax ns => ns.Usings,
                _ => default,
            };
            if (container is null || remaining.Count > 0)
            {
                continue;
            }

            SyntaxToken first = container is BaseNamespaceDeclarationSyntax { Members.Count: > 0 } withMembers
                ? withMembers.Members[0].GetFirstToken()
                : container is CompilationUnitSyntax ? current.GetFirstToken(includeZeroWidth: true) : default;
            if (!first.IsKind(SyntaxKind.None))
            {
                current = current.ReplaceToken(first, first.WithLeadingTrivia(SourceEdits.SkipBlankLines(first.LeadingTrivia)));
            }
        }

        return current;
    }

    /// <summary>
    /// <see cref="Formatter.OrganizeImportsAsync"/> drops blank lines between usings unless
    /// <c>dotnet_separate_import_directive_groups</c> is set. When a using block had blank-line groups and the option is
    /// not set, put a blank line between namespaces with different first segments again.
    /// </summary>
    private static CompilationUnitSyntax RestoreGroups(CompilationUnitSyntax before, CompilationUnitSyntax after)
    {
        List<SyntaxList<UsingDirectiveSyntax>> oldBlocks = GetUsingBlocks(before);
        List<SyntaxList<UsingDirectiveSyntax>> newBlocks = GetUsingBlocks(after);
        if (oldBlocks.Count != newBlocks.Count)
        {
            return after;
        }

        Dictionary<UsingDirectiveSyntax, UsingDirectiveSyntax> replacements = [];
        for (int block = 0; block < oldBlocks.Count; block++)
        {
            if (!oldBlocks[block].Skip(1).Any(StartsWithBlankLine))
            {
                continue;
            }

            SyntaxList<UsingDirectiveSyntax> usings = newBlocks[block];
            for (int index = 1; index < usings.Count; index++)
            {
                if (GroupKey(usings[index - 1]) != GroupKey(usings[index]) && !StartsWithBlankLine(usings[index]))
                {
                    SyntaxTrivia lineBreak = usings[index - 1].GetTrailingTrivia().LastOrDefault(t => t.IsKind(SyntaxKind.EndOfLineTrivia));
                    replacements[usings[index]] = usings[index].WithLeadingTrivia(usings[index].GetLeadingTrivia().Insert(0, lineBreak.IsKind(SyntaxKind.None) ? SyntaxFactory.LineFeed : lineBreak));
                }
            }
        }

        return replacements.Count == 0 ? after : after.ReplaceNodes(replacements.Keys, (original, _) => replacements[original]);
    }

    private static List<SyntaxList<UsingDirectiveSyntax>> GetUsingBlocks(CompilationUnitSyntax root) =>
        [root.Usings, .. root.DescendantNodes().OfType<BaseNamespaceDeclarationSyntax>().Select(n => n.Usings)];

    private static bool StartsWithBlankLine(UsingDirectiveSyntax directive) =>
        directive.GetLeadingTrivia().TakeWhile(t => t.IsKind(SyntaxKind.WhitespaceTrivia) || t.IsKind(SyntaxKind.EndOfLineTrivia)).Any(t => t.IsKind(SyntaxKind.EndOfLineTrivia));

    private static string GroupKey(UsingDirectiveSyntax directive)
    {
        if (directive.Alias is not null)
        {
            return "alias";
        }

        if (!directive.StaticKeyword.IsKind(SyntaxKind.None))
        {
            return "static";
        }

        string name = directive.Name?.ToString() ?? string.Empty;
        int dot = name.IndexOf('.', StringComparison.Ordinal);
        return dot < 0 ? name : name[..dot];
    }
}
