using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Collections.Immutable;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Unilens.Features.Diagnostics;

/// <summary>
/// Finds the documents that may compile differently after a file's declarations changed and checks them for compiler
/// errors within a time budget. A document is a candidate when it is in the file's project or a project that depends on
/// it and names one of the changed identifiers. Matching names rather than resolved references also covers removed and
/// renamed declarations, which no longer resolve; the compiler check then decides. The names are widened first, from
/// declarations read from syntax: to the types that derive from a changed interface or base type at any depth (they
/// need not name it), and to the members whose signature has a type whose values may now break, so a file that only
/// writes <c>new(…)</c> or <c>var w = Factory.Make(); w + w</c> is found through <c>Make</c>.
/// </summary>
internal sealed class DependentsChecker
{
    // Indexes live as long as their syntax tree; unchanged documents keep their tree between edits.
    private readonly ConditionalWeakTable<SyntaxTree, TreeIndex> _indexes = [];

    /// <summary>Checks the dependents of <paramref name="sources"/> that use what <paramref name="change"/> names.</summary>
    /// <param name="solution">The current solution.</param>
    /// <param name="sources">The changed documents; they are not dependents of themselves.</param>
    /// <param name="change">The names to look for (<see cref="PublicSurface.AllDocuments"/> for every document) and the types to widen them by.</param>
    /// <param name="recheck">
    /// Files to check whatever names they use, before the others: those that failed or were not reached in an earlier check.
    /// </param>
    /// <param name="clock">Started when the request began.</param>
    /// <param name="deadline">The time on <paramref name="clock"/> to stop checking; documents left are counted as not checked.</param>
    /// <param name="cancellationToken">The request's cancellation.</param>
    public async Task<DependentsResult> CheckAsync(
        Solution solution,
        IReadOnlyCollection<Document> sources,
        SurfaceChange change,
        IReadOnlySet<string> recheck,
        Stopwatch clock,
        TimeSpan deadline,
        CancellationToken cancellationToken)
    {
        HashSet<string> sourcePaths = new(sources.Select(d => d.FilePath).OfType<string>(), PathComparer.Instance);
        HashSet<ProjectId> sourceProjects = [.. sources.Select(d => d.Project.Id)];
        ProjectDependencyGraph graph = solution.GetProjectDependencyGraph();
        HashSet<ProjectId> projects = [.. sourceProjects.SelectMany(id => graph.GetProjectsThatTransitivelyDependOnThisProject(id).Prepend(id))];

        Document[] scope = [.. projects
            .Select(solution.GetProject)
            .OfType<Project>()
            .SelectMany(p => p.Documents)
            .Where(d => d.FilePath is not null)];
        Document[] documents = [.. scope.Where(d => !sourcePaths.Contains(d.FilePath!))];
        bool all = change.SearchNames.Contains(PublicSurface.AllDocuments);
        FrozenSet<string> names = all ? change.SearchNames : await WidenAsync(scope, change, cancellationToken).ConfigureAwait(false);
        ConcurrentBag<Document> candidates = [];
        await Parallel.ForEachAsync(documents, cancellationToken, async (document, token) =>
        {
            if (all || recheck.Contains(document.FilePath!) || await UsesAnyAsync(document, names, token).ConfigureAwait(false))
            {
                candidates.Add(document);
            }
        }).ConfigureAwait(false);

        // Files left from an earlier check first, so repeated checks that run out of time still make progress; then the
        // file's own project: its documents are the likeliest to break, and the cheapest to bind.
        Document[] ordered = [.. candidates
            .OrderBy(d => recheck.Contains(d.FilePath!) ? 0 : 1)
            .ThenBy(d => sourceProjects.Contains(d.Project.Id) ? 0 : 1)
            .ThenBy(d => d.FilePath, StringComparer.OrdinalIgnoreCase)
            .ThenBy(d => d.Project.Name, StringComparer.Ordinal)];
        int fileCount = ordered.Select(d => d.FilePath!).Distinct(PathComparer.Instance).Count();

        ConcurrentBag<Diagnostic> errors = [];
        ConcurrentDictionary<string, bool> checkedFiles = new(PathComparer.Instance);
        TimeSpan remaining = deadline - clock.Elapsed;
        bool complete = ordered.Length == 0;
        if (ordered.Length > 0 && remaining > TimeSpan.Zero)
        {
            using CancellationTokenSource budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            budget.CancelAfter(remaining);
            ConcurrentDictionary<string, int> pendingDocuments = new(
                ordered.GroupBy(d => d.FilePath!, PathComparer.Instance).ToDictionary(g => g.Key, g => g.Count(), PathComparer.Instance),
                PathComparer.Instance);
            try
            {
                ParallelOptions options = new() { CancellationToken = budget.Token, MaxDegreeOfParallelism = Environment.ProcessorCount };
                await Parallel.ForEachAsync(ordered, options, async (document, token) =>
                {
                    foreach (Diagnostic error in await DiagnosticCollector.GetErrorsAsync(document, token).ConfigureAwait(false))
                    {
                        errors.Add(error);
                    }

                    // A file in several projects counts once, when all its documents are done.
                    if (pendingDocuments.AddOrUpdate(document.FilePath!, 0, (_, count) => count - 1) == 0)
                    {
                        checkedFiles[document.FilePath!] = true;
                    }
                }).ConfigureAwait(false);
                complete = true;
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                // The budget ran out; what was checked is reported.
            }
        }

        ImmutableHashSet<string> unreached = complete
            ? []
            : [.. ordered.Select(d => d.FilePath!).Where(path => !checkedFiles.ContainsKey(path))];
        return new DependentsResult(fileCount, complete ? fileCount : checkedFiles.Count, [.. errors], complete, unreached.WithComparer(PathComparer.Instance));
    }

    /// <summary>
    /// The change's names plus the types that derive from its hierarchy types (to any depth) and the members whose
    /// signature has a type of its implicit uses (or a type derived from one whose base list changed).
    /// </summary>
    private async Task<FrozenSet<string>> WidenAsync(IReadOnlyList<Document> scope, SurfaceChange change, CancellationToken cancellationToken)
    {
        if (change.HierarchyTypes.Count == 0 && change.ImplicitUseTypes.Count == 0)
        {
            return change.SearchNames;
        }

        ConcurrentBag<TreeIndex> indexes = [];
        await Parallel.ForEachAsync(scope, cancellationToken, async (document, token) =>
        {
            if (await GetIndexAsync(document, token).ConfigureAwait(false) is { } index)
            {
                indexes.Add(index);
            }
        }).ConfigureAwait(false);
        TypeDeclarationName[] types = [.. indexes.SelectMany(i => i.Types)];

        HashSet<string> names = [.. change.SearchNames];
        HashSet<string> hierarchy = Derive(types, change.HierarchyTypes);
        names.UnionWith(hierarchy);
        HashSet<string> valueTypes = Derive(types, change.ImplicitUseTypes.Where(change.HierarchyTypes.Contains));
        valueTypes.UnionWith(change.ImplicitUseTypes);
        if (valueTypes.Count > 0)
        {
            foreach (MemberDeclarationName member in indexes.SelectMany(i => i.Members))
            {
                if (member.SignatureNames.Any(valueTypes.Contains))
                {
                    names.Add(member.Name);
                }
            }
        }

        return names.ToFrozenSet(StringComparer.Ordinal);
    }

    /// <summary>The seeds and every type whose base list names one of them or of the types found so far.</summary>
    private static HashSet<string> Derive(IReadOnlyCollection<TypeDeclarationName> types, IEnumerable<string> seeds)
    {
        HashSet<string> found = new(seeds, StringComparer.Ordinal);
        bool grew = found.Count > 0;
        while (grew)
        {
            grew = false;
            foreach (TypeDeclarationName type in types)
            {
                if (!found.Contains(type.Name) && type.BaseNames.Any(found.Contains))
                {
                    found.Add(type.Name);
                    grew = true;
                }
            }
        }

        return found;
    }

    private async Task<bool> UsesAnyAsync(Document document, FrozenSet<string> names, CancellationToken cancellationToken) =>
        await GetIndexAsync(document, cancellationToken).ConfigureAwait(false) is { } index && names.Any(index.Identifiers.Contains);

    private async Task<TreeIndex?> GetIndexAsync(Document document, CancellationToken cancellationToken)
    {
        SyntaxTree? tree = await document.GetSyntaxTreeAsync(cancellationToken).ConfigureAwait(false);
        return tree is null ? null : _indexes.GetValue(tree, TreeIndex.Read);
    }

    /// <summary>A type declaration and the identifiers of its base list.</summary>
    private sealed record TypeDeclarationName(string Name, string[] BaseNames);

    /// <summary>A member a value can come from (method, property, field, event, record parameter) and the identifiers of its type and parameters.</summary>
    private sealed record MemberDeclarationName(string Name, string[] SignatureNames);

    /// <summary>What the dependents check reads from a syntax tree: its identifiers and its declarations.</summary>
    private sealed class TreeIndex
    {
        private TreeIndex(FrozenSet<string> identifiers, ImmutableArray<TypeDeclarationName> types, ImmutableArray<MemberDeclarationName> members)
        {
            Identifiers = identifiers;
            Types = types;
            Members = members;
        }

        public FrozenSet<string> Identifiers { get; }

        public ImmutableArray<TypeDeclarationName> Types { get; }

        public ImmutableArray<MemberDeclarationName> Members { get; }

        public static TreeIndex Read(SyntaxTree tree)
        {
            SyntaxNode root = tree.GetRoot();
            HashSet<string> identifiers = new(StringComparer.Ordinal);
            List<TypeDeclarationName> types = [];
            List<MemberDeclarationName> members = [];
            foreach (SyntaxNode node in root.DescendantNodes(n => n is not (BlockSyntax or ArrowExpressionClauseSyntax)))
            {
                switch (node)
                {
                    case TypeDeclarationSyntax { BaseList: { } baseList } type:
                        types.Add(new TypeDeclarationName(type.Identifier.ValueText, Names(baseList)));
                        if (type.ParameterList is { } parameters)
                        {
                            members.AddRange(parameters.Parameters.Where(p => p.Type is not null).Select(p => new MemberDeclarationName(p.Identifier.ValueText, Names(p.Type!))));
                        }

                        break;
                    case TypeDeclarationSyntax { ParameterList: { } recordParameters }:
                        members.AddRange(recordParameters.Parameters.Where(p => p.Type is not null).Select(p => new MemberDeclarationName(p.Identifier.ValueText, Names(p.Type!))));
                        break;
                    case MethodDeclarationSyntax method:
                        members.Add(new MemberDeclarationName(method.Identifier.ValueText, [.. Names(method.ReturnType), .. method.ParameterList.Parameters.Where(p => p.Type is not null).SelectMany(p => Names(p.Type!))]));
                        break;
                    case PropertyDeclarationSyntax property:
                        members.Add(new MemberDeclarationName(property.Identifier.ValueText, Names(property.Type)));
                        break;
                    case EventDeclarationSyntax @event:
                        members.Add(new MemberDeclarationName(@event.Identifier.ValueText, Names(@event.Type)));
                        break;
                    case BaseFieldDeclarationSyntax field:
                        string[] fieldType = Names(field.Declaration.Type);
                        members.AddRange(field.Declaration.Variables.Select(v => new MemberDeclarationName(v.Identifier.ValueText, fieldType)));
                        break;
                }
            }

            foreach (SyntaxToken token in root.DescendantTokens())
            {
                if (token.IsKind(SyntaxKind.IdentifierToken))
                {
                    identifiers.Add(token.ValueText);
                }
            }

            return new TreeIndex(identifiers.ToFrozenSet(StringComparer.Ordinal), [.. types], [.. members]);
        }

        private static string[] Names(SyntaxNode node) =>
            [.. node.DescendantTokens().Where(t => t.IsKind(SyntaxKind.IdentifierToken)).Select(t => t.ValueText).Distinct(StringComparer.Ordinal)];
    }
}

/// <summary>The outcome of a dependents check.</summary>
/// <param name="FileCount">Files that use a changed name (candidates).</param>
/// <param name="CheckedCount">Files checked before the budget ran out.</param>
/// <param name="Errors">Compiler errors found in the checked files.</param>
/// <param name="IsComplete">Whether every candidate was checked.</param>
/// <param name="UncheckedFiles">The candidates the budget did not reach.</param>
internal sealed record DependentsResult(int FileCount, int CheckedCount, ImmutableArray<Diagnostic> Errors, bool IsComplete, ImmutableHashSet<string> UncheckedFiles);
