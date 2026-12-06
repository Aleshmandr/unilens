using Microsoft.CodeAnalysis;
using Unilens.Output;
using Unilens.Projects;
using Unilens.Symbols;
using Unilens.Workspace;

namespace Unilens.Features.Navigation;

/// <summary>
/// <c>find_symbol</c>: declarations whose name matches a pattern (see <see cref="NameMatcher"/>), best matches first,
/// source projects before packages. <c>Type.Member</c> patterns match the member name and its containing type.
/// </summary>
public sealed class SymbolSearch
{
    private readonly ProjectSession _session;

    public SymbolSearch(ProjectSession session)
    {
        _session = session;
    }

    /// <summary>Searches the solution and formats the matches.</summary>
    /// <param name="solution">The solution snapshot.</param>
    /// <param name="query">A name, prefix, camel-hump abbreviation or substring; <c>Type.Member</c> narrows by container.</param>
    /// <param name="kind">Optional kind filter (<see cref="NavigationSymbols.Kinds"/>).</param>
    /// <param name="limit">The most matches to list.</param>
    /// <param name="includePackages">Also search package projects and referenced assemblies (types, and members of matching types).</param>
    /// <param name="cancellationToken">Cancellation.</param>
    public async Task<string> FindAsync(Solution solution, string query, string? kind, int limit, bool includePackages, CancellationToken cancellationToken)
    {
        if (!NavigationSymbols.IsKnownKind(kind))
        {
            return $"Unknown kind '{kind}'. Use one of: {string.Join(", ", NavigationSymbols.Kinds)}.";
        }

        // Constructors are listed with their type, not by themselves: a search for them would always come back empty.
        if (string.Equals(kind?.Trim(), "constructor", StringComparison.OrdinalIgnoreCase))
        {
            return "find_symbol lists types and members, not constructors: search for the type, then address a constructor as Type.Type, Type..ctor or Type.Type(int) in the other tools.";
        }

        Pattern? pattern = Pattern.Parse(query);
        if (pattern is null)
        {
            return "Give a name to search for: a full name, a prefix, camel humps (GSys for GameplaySystem) or a part of it; Type.Member narrows by type.";
        }

        Dictionary<string, Match> matches = new(StringComparer.Ordinal);
        foreach (Project project in solution.Projects)
        {
            bool package = _session.GetProjectKind(project.Id) == ProjectKind.Package;
            if (package && !includePackages)
            {
                continue;
            }

            Compilation? compilation = await project.GetCompilationAsync(cancellationToken).ConfigureAwait(false);
            if (compilation is null)
            {
                continue;
            }

            SymbolFilter filter = string.Equals(kind?.Trim(), "namespace", StringComparison.OrdinalIgnoreCase) ? SymbolFilter.Namespace : SymbolFilter.TypeAndMember;
            foreach (ISymbol symbol in compilation.GetSymbolsWithName(name => NameMatcher.Rank(name, pattern.Name) is not null, filter, cancellationToken))
            {
                Add(matches, symbol, pattern, kind, package ? Origin.Package : Origin.Source, solution);
            }
        }

        if (includePackages)
        {
            await AddMetadataAsync(matches, solution, pattern, kind, cancellationToken).ConfigureAwait(false);
        }

        List<Match> ordered = [.. matches.Values
            .OrderBy(m => m.Origin)
            .ThenBy(m => m.Rank)
            .ThenBy(m => m.Symbol is INamedTypeSymbol ? 0 : 1)
            .ThenBy(m => m.Symbol.Name.Length)
            .ThenBy(m => m.QualifiedName, StringComparer.Ordinal)];

        TextReport report = new(_session);
        if (ordered.Count == 0)
        {
            report.Line($"No declarations match '{query}'{(kind is null ? string.Empty : $" of kind {kind}")}{(includePackages ? string.Empty : " in source projects; set includePackages to search packages and assemblies too")}.");
            if (_session.DescribeUnloadedScripts(query) is { } note)
            {
                report.Line(note);
            }

            return report.ToString();
        }

        string scope = includePackages ? "source first, then packages and assemblies" : "source projects";
        report.Line($"{NavigationFormat.Plural(ordered.Count, "declaration")} {(ordered.Count == 1 ? "matches" : "match")} '{query}' ({scope}):");
        report.List(ordered, limit, (r, match) => r.Line($"{SymbolFormat.GetKind(match.Symbol)}  {NavigationSymbols.Display(match.Symbol)}  {match.Where}"));
        return report.ToString();
    }

    private void Add(Dictionary<string, Match> matches, ISymbol symbol, Pattern pattern, string? kind, Origin origin, Solution solution)
    {
        if (!IsListed(symbol) || !NavigationSymbols.MatchesKind(symbol, kind) || pattern.RankOf(symbol) is not { } rank)
        {
            return;
        }

        SourcePlace? place = symbol.Locations.Select(l => SourcePlace.From(l, solution, _session)).FirstOrDefault(p => p is not null);
        string where = place is not null
            ? place.Position + (place.IsGenerated ? "  [generated]" : string.Empty)
            : $"{symbol.ContainingAssembly?.Name} (metadata)";
        string key = SymbolFormat.GetDocumentationId(symbol) + "|" + (place?.Key ?? symbol.ContainingAssembly?.Name);
        if (!matches.ContainsKey(key))
        {
            matches[key] = new Match(symbol, rank, origin, SymbolFormat.GetQualifiedName(symbol), where);
        }
    }

    private async Task AddMetadataAsync(Dictionary<string, Match> matches, Solution solution, Pattern pattern, string? kind, CancellationToken cancellationToken)
    {
        HashSet<string> seen = new(StringComparer.Ordinal);
        foreach (Project project in solution.Projects.Where(p => _session.GetProjectKind(p.Id) == ProjectKind.Source))
        {
            Compilation? compilation = await project.GetCompilationAsync(cancellationToken).ConfigureAwait(false);
            if (compilation is null)
            {
                continue;
            }

            foreach (MetadataReference reference in compilation.References)
            {
                if (compilation.GetAssemblyOrModuleSymbol(reference) is not IAssemblySymbol assembly || !seen.Add(assembly.Identity.GetDisplayName()))
                {
                    continue;
                }

                // Package assemblies are the project's own dependencies: search their members too. Engine and framework
                // assemblies are large, so only members of types the pattern's container part names.
                bool package = _session.Model?.FindProjectByAssemblyName(assembly.Name) is not null;
                Origin origin = package ? Origin.Package : Origin.Metadata;

                Stack<INamespaceOrTypeSymbol> pending = new([assembly.GlobalNamespace]);
                while (pending.Count > 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    INamespaceOrTypeSymbol current = pending.Pop();
                    foreach (INamespaceOrTypeSymbol child in current.GetMembers().OfType<INamespaceOrTypeSymbol>())
                    {
                        if (child is INamedTypeSymbol type && type.DeclaredAccessibility is not (Accessibility.Public or Accessibility.Protected or Accessibility.ProtectedOrInternal))
                        {
                            continue;
                        }

                        pending.Push(child);
                        if (child is not INamedTypeSymbol named)
                        {
                            continue;
                        }

                        Add(matches, named, pattern, kind, origin, solution);
                        if (package || (pattern.Container is not null && NameMatcher.Rank(named.Name, pattern.Container) is not null))
                        {
                            foreach (ISymbol member in named.GetMembers().Where(m => m.DeclaredAccessibility is Accessibility.Public or Accessibility.Protected))
                            {
                                Add(matches, member, pattern, kind, origin, solution);
                            }
                        }
                    }
                }
            }
        }
    }

    private static bool IsListed(ISymbol symbol) =>
        !symbol.IsImplicitlyDeclared
        && symbol is not IMethodSymbol { MethodKind: not (MethodKind.Ordinary or MethodKind.Constructor or MethodKind.StaticConstructor or MethodKind.UserDefinedOperator or MethodKind.Conversion or MethodKind.Destructor) }
        && symbol is not IMethodSymbol { MethodKind: MethodKind.Constructor or MethodKind.StaticConstructor };

    private enum Origin
    {
        Source,
        Package,
        Metadata,
    }

    private sealed record Match(ISymbol Symbol, int Rank, Origin Origin, string QualifiedName, string Where);

    /// <summary>A search pattern: the name part, and the container part of <c>Container.Name</c>.</summary>
    private sealed record Pattern(string Name, string? Container)
    {
        public static Pattern? Parse(string? text)
        {
            if (string.IsNullOrWhiteSpace(text))
            {
                return null;
            }

            string value = text.Trim();
            if (value.StartsWith("global::", StringComparison.Ordinal))
            {
                value = value[8..];
            }

            int cut = value.IndexOfAny(['<', '(', '`']);
            if (cut >= 0)
            {
                value = value[..cut];
            }

            string[] parts = value.Split('.', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (parts.Length == 0)
            {
                return null;
            }

            string name = parts[^1].TrimStart('@');
            return name.Length == 0 ? null : new Pattern(name, parts.Length > 1 ? parts[^2].TrimStart('@') : null);
        }

        /// <summary>The rank of a symbol's name; with a container part, its containing type or namespace must match too.</summary>
        public int? RankOf(ISymbol symbol)
        {
            if (NameMatcher.Rank(symbol.Name, Name) is not { } rank)
            {
                return null;
            }

            if (Container is null)
            {
                return rank;
            }

            for (ISymbol? container = symbol.ContainingSymbol; container is INamedTypeSymbol or INamespaceSymbol { IsGlobalNamespace: false }; container = container.ContainingSymbol)
            {
                if (NameMatcher.Rank(container.Name, Container) is { } containerRank)
                {
                    return rank * 8 + containerRank;
                }
            }

            return null;
        }
    }
}
