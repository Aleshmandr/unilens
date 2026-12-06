using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.FindSymbols;
using Unilens.Output;
using Unilens.Symbols;
using Unilens.Workspace;

namespace Unilens.Features.Navigation;

/// <summary>
/// <c>find_implementations</c>: the types implementing an interface or deriving from a class, the members implementing
/// an interface member or overriding a virtual or abstract one; for a type also its base types and interfaces, for a
/// member what it overrides and implements.
/// </summary>
public sealed class ImplementationSearch
{
    private readonly ProjectSession _session;
    private readonly SymbolResolver _resolver;

    public ImplementationSearch(ProjectSession session, SymbolResolver resolver)
    {
        _session = session;
        _resolver = resolver;
    }

    /// <summary>Resolves the query and lists its implementations.</summary>
    /// <param name="solution">The solution snapshot.</param>
    /// <param name="query">The symbol.</param>
    /// <param name="transitive">Include indirect ones: types deriving from an implementing type, overrides of overrides.</param>
    /// <param name="limit">The most entries per list.</param>
    /// <param name="cancellationToken">Cancellation.</param>
    public async Task<string> FindAsync(Solution solution, SymbolQuery query, bool transitive, int limit, CancellationToken cancellationToken)
    {
        (SymbolResolution.Found? found, string? failure) = await NavigationSymbols.ResolveAsync(_resolver, solution, query, cancellationToken).ConfigureAwait(false);
        if (found is null)
        {
            return failure!;
        }

        TextReport report = new(_session);
        ISymbol symbol = found.Symbol;
        report.Line($"{NavigationSymbols.Describe(symbol)}  {Where(symbol, solution)}");
        switch (symbol)
        {
            case INamedTypeSymbol type:
                AppendHierarchy(report, type);
                await AppendTypeImplementationsAsync(report, solution, type, transitive, limit, cancellationToken).ConfigureAwait(false);
                break;
            case IMethodSymbol or IPropertySymbol or IEventSymbol:
                await AppendMemberImplementationsAsync(report, solution, symbol, transitive, limit, cancellationToken).ConfigureAwait(false);
                break;
            default:
                report.Line("Implementations exist only for types and for methods, properties and events; use find_references for this symbol.");
                break;
        }

        return report.ToString();
    }

    private static void AppendHierarchy(TextReport report, INamedTypeSymbol type)
    {
        List<string> chain = [];
        for (INamedTypeSymbol? current = type.BaseType; current is not null && current.SpecialType != SpecialType.System_Object; current = current.BaseType)
        {
            if (current.SpecialType is SpecialType.System_ValueType or SpecialType.System_Enum or SpecialType.System_MulticastDelegate)
            {
                break;
            }

            chain.Add(SymbolFormat.GetQualifiedName(current));
        }

        if (chain.Count > 0)
        {
            report.Line("Base types: " + string.Join(" → ", chain));
        }

        if (!type.AllInterfaces.IsEmpty)
        {
            HashSet<INamedTypeSymbol> direct = new(type.Interfaces, SymbolEqualityComparer.Default);
            report.Line("Interfaces: " + string.Join(", ", type.AllInterfaces.Select(i =>
                SymbolFormat.GetQualifiedName(i) + (direct.Contains(i) ? string.Empty : " (inherited)"))));
        }
    }

    private async Task AppendTypeImplementationsAsync(
        TextReport report, Solution solution, INamedTypeSymbol type, bool transitive, int limit, CancellationToken cancellationToken)
    {
        switch (type.TypeKind)
        {
            case TypeKind.Interface:
            {
                IEnumerable<INamedTypeSymbol> implementations = await SymbolFinder.FindImplementationsAsync(type, solution, transitive, cancellationToken: cancellationToken).ConfigureAwait(false);
                AppendTypes(report, solution, "Implemented by", implementations, t => t.Interfaces.Any(i => SameType(i, type)), limit);
                IEnumerable<INamedTypeSymbol> derived = await SymbolFinder.FindDerivedInterfacesAsync(type, solution, transitive, cancellationToken: cancellationToken).ConfigureAwait(false);
                AppendTypes(report, solution, "Derived interfaces", derived, t => t.Interfaces.Any(i => SameType(i, type)), limit, omitWhenEmpty: true);
                break;
            }

            case TypeKind.Class when !type.IsSealed && !type.IsStatic:
            {
                IEnumerable<INamedTypeSymbol> derived = await SymbolFinder.FindDerivedClassesAsync(type, solution, transitive, cancellationToken: cancellationToken).ConfigureAwait(false);
                AppendTypes(report, solution, "Derived classes", derived, t => SameType(t.BaseType, type), limit);
                break;
            }

            case TypeKind.Class:
                report.Line($"A {(type.IsStatic ? "static" : "sealed")} class: nothing derives from it.");
                break;
            default:
                report.Line($"A {SymbolFormat.GetKind(type)}: nothing can derive from it.");
                break;
        }
    }

    private void AppendTypes(
        TextReport report, Solution solution, string title, IEnumerable<INamedTypeSymbol> types, Func<INamedTypeSymbol, bool> isDirect, int limit, bool omitWhenEmpty = false)
    {
        List<INamedTypeSymbol> list = [.. types
            .Select(t => (INamedTypeSymbol)t.OriginalDefinition)
            .DistinctBy(t => SymbolFormat.GetDocumentationId(t))
            .OrderBy(t => NavigationSymbols.IsInSource(t) ? 0 : 1)
            .ThenBy(t => isDirect(t) ? 0 : 1)
            .ThenBy(t => SymbolFormat.GetQualifiedName(t), StringComparer.Ordinal)];
        if (list.Count == 0)
        {
            if (!omitWhenEmpty)
            {
                report.Line($"{title}: none in this project's code.");
            }

            return;
        }

        report.Line($"{title}: {NavigationFormat.Plural(list.Count, "type")}");
        report.List(list, limit, (r, t) =>
            r.Line($"  {SymbolFormat.GetKind(t)} {SymbolFormat.GetQualifiedName(t)}  {Where(t, solution)}{(isDirect(t) ? string.Empty : "  [indirect]")}"));
    }

    private async Task AppendMemberImplementationsAsync(
        TextReport report, Solution solution, ISymbol member, bool transitive, int limit, CancellationToken cancellationToken)
    {
        if (NavigationSymbols.GetOverridden(member) is { } overridden)
        {
            report.Line($"Overrides: {NavigationSymbols.Display(overridden.OriginalDefinition)}  {Where(overridden, solution)}");
        }

        foreach (ISymbol implemented in NavigationSymbols.GetImplementedInterfaceMembers(member))
        {
            report.Line($"Implements: {NavigationSymbols.Display(implemented.OriginalDefinition)}  {Where(implemented, solution)}");
        }

        bool inInterface = member.ContainingType?.TypeKind == TypeKind.Interface;
        bool overridable = member.IsVirtual || member.IsAbstract || member.IsOverride;
        if (!inInterface && (!overridable || member.IsSealed || member.ContainingType?.IsSealed == true))
        {
            report.Line("Not virtual, abstract or an interface member: nothing implements or overrides it.");
            return;
        }

        List<ISymbol> results = [];
        if (inInterface)
        {
            results.AddRange(await SymbolFinder.FindImplementationsAsync(member, solution, cancellationToken: cancellationToken).ConfigureAwait(false));
        }

        if (overridable && !inInterface)
        {
            IEnumerable<ISymbol> overrides = await SymbolFinder.FindOverridesAsync(member, solution, cancellationToken: cancellationToken).ConfigureAwait(false);
            results.AddRange(transitive ? overrides : overrides.Where(o => SameMember(NavigationSymbols.GetOverridden(o), member)));
        }

        // An override of an override is indirect; every implementation of an interface member implements it itself.
        bool IsDirect(ISymbol s) => inInterface || SameMember(NavigationSymbols.GetOverridden(s), member);
        List<ISymbol> list = [.. results
            .Select(s => s.OriginalDefinition)
            .DistinctBy(s => SymbolFormat.GetDocumentationId(s))
            .OrderBy(s => NavigationSymbols.IsInSource(s) ? 0 : 1)
            .ThenBy(s => IsDirect(s) ? 0 : 1)
            .ThenBy(s => SymbolFormat.GetQualifiedName(s), StringComparer.Ordinal)];
        string title = inInterface ? "Implementations" : "Overridden by";
        if (list.Count == 0)
        {
            report.Line($"{title}: none in this project's code.");
            return;
        }

        report.Line($"{title}: {list.Count}");
        report.List(list, limit, (r, s) => r.Line($"  {NavigationSymbols.Display(s)}  {Where(s, solution)}{(s.IsAbstract ? "  [abstract]" : string.Empty)}{(IsDirect(s) ? string.Empty : "  [indirect]")}"));
    }

    private string Where(ISymbol symbol, Solution solution)
    {
        List<SourcePlace> places = SourcePlace.OfDeclarations(symbol, solution, _session);
        if (places.Count == 0)
        {
            return $"{symbol.ContainingAssembly?.Name} (metadata)";
        }

        return places[0].Position + (places.Count > 1 ? $" (+{NavigationFormat.Plural(places.Count - 1, "part")})" : string.Empty) + (places[0].IsGenerated ? " [generated]" : string.Empty);
    }

    private static bool SameType(INamedTypeSymbol? candidate, INamedTypeSymbol type) =>
        candidate is not null && SymbolFormat.GetDocumentationId(candidate.OriginalDefinition) == SymbolFormat.GetDocumentationId(type);

    private static bool SameMember(ISymbol? candidate, ISymbol member) =>
        candidate is not null && SymbolFormat.GetDocumentationId(candidate.OriginalDefinition) == SymbolFormat.GetDocumentationId(member);
}
