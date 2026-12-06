using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.FindSymbols;
using Unilens.Symbols;

namespace Unilens.Features.Navigation;

/// <summary>
/// The references Roslyn's search misses across reference profiles. Unity compiles runtime assemblies against
/// <c>netstandard.dll</c> and editor assemblies against <c>mscorlib.dll</c> with a <c>netstandard</c> facade, so a
/// framework member such as <c>IReadOnlyCollection&lt;T&gt;.Count</c> is a different symbol in each. Roslyn walks the
/// projects once, in dependency order, and a project that does not depend on the searched symbol's project finds the
/// uses of its own profile's member only when a project that bridges both was walked first; that order follows the
/// project ids, so the answer depended on the daemon. This searches those projects for their own counterpart of every
/// framework member the symbol implements or overrides (or of the symbol itself), so no order is needed.
/// </summary>
internal static class CrossProfileReferences
{
    /// <summary>
    /// References to the counterparts of <paramref name="symbol"/>'s framework members in projects with another
    /// reference profile; empty when the symbol implements or overrides no member from an assembly.
    /// </summary>
    public static async Task<IReadOnlyList<ReferencedSymbol>> FindAsync(Solution solution, ISymbol symbol, CancellationToken cancellationToken)
    {
        List<ISymbol> roots = FindMetadataRoots(symbol);
        if (roots.Count == 0)
        {
            return [];
        }

        // Projects that depend on the symbol's own project see it in their compilation, so Roslyn's walk finds their uses.
        ProjectId? declaring = SymbolFormat.GetSourceLocation(symbol.OriginalDefinition)?.SourceTree is { } tree ? solution.GetDocumentId(tree)?.ProjectId : null;
        ProjectDependencyGraph graph = solution.GetProjectDependencyGraph();
        Project[] candidates = [.. solution.Projects.Where(p => declaring is null
            || (p.Id != declaring && !graph.GetProjectsThatThisProjectTransitivelyDependsOn(p.Id).Contains(declaring)))];
        List<ReferencedSymbol> found = [];
        foreach (ISymbol root in roots)
        {
            if (DocumentationCommentId.CreateDeclarationId(root) is not { } id || root.ContainingAssembly is not { } rootAssembly)
            {
                continue;
            }

            Dictionary<AssemblyIdentity, (ISymbol Counterpart, List<Document> Documents)> groups = [];
            foreach (Project project in candidates)
            {
                Compilation? compilation = await project.GetCompilationAsync(cancellationToken).ConfigureAwait(false);
                if (compilation is null)
                {
                    continue;
                }

                ISymbol[] matches = [.. DocumentationCommentId.GetSymbolsForDeclarationId(id, compilation)
                    .Where(m => m.ContainingAssembly is not null && !m.Locations.Any(l => l.IsInSource))];
                // A project that sees the root's own assembly is searched by Roslyn's walk already.
                if (matches.Length == 0 || matches.Any(m => m.ContainingAssembly.Identity.Equals(rootAssembly.Identity)))
                {
                    continue;
                }

                ISymbol counterpart = matches.OrderBy(m => m.ContainingAssembly.Name, StringComparer.Ordinal).First();
                if (!groups.TryGetValue(counterpart.ContainingAssembly.Identity, out (ISymbol Counterpart, List<Document> Documents) group))
                {
                    group = (counterpart, []);
                    groups[counterpart.ContainingAssembly.Identity] = group;
                }

                group.Documents.AddRange(project.Documents);
            }

            foreach ((ISymbol counterpart, List<Document> documents) in groups.Values)
            {
                found.AddRange(await SymbolFinder.FindReferencesAsync(counterpart, solution, documents.ToImmutableHashSet(), cancellationToken).ConfigureAwait(false));
            }
        }

        return found;
    }

    /// <summary>
    /// The symbol, when it comes from an assembly, and every member from an assembly it overrides or implements,
    /// directly or through other members.
    /// </summary>
    internal static List<ISymbol> FindMetadataRoots(ISymbol symbol)
    {
        List<ISymbol> roots = [];
        HashSet<ISymbol> seen = new(SymbolEqualityComparer.Default);
        Stack<ISymbol> pending = new();
        pending.Push(symbol.OriginalDefinition);
        while (pending.TryPop(out ISymbol? current))
        {
            if (!seen.Add(current))
            {
                continue;
            }

            if ((current is INamedTypeSymbol or IMethodSymbol or IPropertySymbol or IEventSymbol or IFieldSymbol)
                && !current.Locations.Any(l => l.IsInSource))
            {
                roots.Add(current);
            }

            foreach (ISymbol above in GetOverriddenAndImplemented(current))
            {
                pending.Push(above.OriginalDefinition);
            }
        }

        return roots;
    }

    private static IEnumerable<ISymbol> GetOverriddenAndImplemented(ISymbol symbol)
    {
        (ISymbol? overridden, IEnumerable<ISymbol> explicitImplementations) = symbol switch
        {
            IMethodSymbol method => (method.OverriddenMethod, method.ExplicitInterfaceImplementations.Cast<ISymbol>()),
            IPropertySymbol property => (property.OverriddenProperty, property.ExplicitInterfaceImplementations.Cast<ISymbol>()),
            IEventSymbol @event => ((ISymbol?)@event.OverriddenEvent, @event.ExplicitInterfaceImplementations.Cast<ISymbol>()),
            _ => (null, []),
        };
        if (overridden is not null)
        {
            yield return overridden;
        }

        foreach (ISymbol member in explicitImplementations)
        {
            yield return member;
        }

        if (symbol is not (IMethodSymbol or IPropertySymbol or IEventSymbol) || symbol.ContainingType is not { } type)
        {
            yield break;
        }

        // An implicit implementation has the interface member's name.
        foreach (INamedTypeSymbol @interface in type.AllInterfaces)
        {
            foreach (ISymbol member in @interface.GetMembers(symbol.Name))
            {
                if (SymbolEqualityComparer.Default.Equals(type.FindImplementationForInterfaceMember(member)?.OriginalDefinition, symbol))
                {
                    yield return member;
                }
            }
        }
    }
}
