using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.FindSymbols;
using Unilens.Output;
using Unilens.Symbols;
using Unilens.Unity;
using Unilens.Workspace;

namespace Unilens.Features.Navigation;

/// <summary>
/// <c>find_references</c>: every reference to a symbol in the solution, grouped by file. Roslyn's search cascades as an
/// IDE's does: a type includes its constructors (<c>new T()</c> and a target-typed <c>new()</c> are marked <c>[new]</c>), a property its accessors, a
/// method the members it implements, overrides or is implemented by (marked <c>[via …]</c>). Writes, event
/// subscriptions and candidate (unresolved) references are marked. The same place in a file linked into several
/// projects is listed once. Uses through a framework member in projects compiled against another profile come from
/// <see cref="CrossProfileReferences"/>.
/// </summary>
public sealed class ReferenceSearch
{
    private const int MaxRemainingFiles = 15;

    private readonly ProjectSession _session;
    private readonly SymbolResolver _resolver;

    public ReferenceSearch(ProjectSession session, SymbolResolver resolver)
    {
        _session = session;
        _resolver = resolver;
    }

    /// <summary>Resolves the query and lists its references.</summary>
    public async Task<string> FindAsync(Solution solution, SymbolQuery query, bool includeDeclaration, int limit, CancellationToken cancellationToken)
    {
        (SymbolResolution.Found? found, string? failure) = await NavigationSymbols.ResolveAsync(_resolver, solution, query, cancellationToken).ConfigureAwait(false);
        if (found is null)
        {
            return failure!;
        }

        ISymbol symbol = found.Symbol;
        List<Reference> references = await CollectAsync(solution, symbol, includeDeclaration, cancellationToken).ConfigureAwait(false);
        TextReport report = new(_session);
        int codeReferences = references.Count(r => r.Usage is not null);
        List<IGrouping<string, Reference>> files = [.. references.GroupBy(r => r.Place.Path)];
        report.Line($"{NavigationFormat.Plural(codeReferences, "reference")} to {NavigationSymbols.Describe(symbol)}" +
            (files.Count > 0 ? $" in {NavigationFormat.Plural(files.Count, "file")}" : string.Empty) + Counts(references));

        List<Reference> visible = limit > 0 && references.Count > limit ? references[..limit] : references;
        foreach (IGrouping<string, Reference> file in visible.GroupBy(r => r.Place.Path))
        {
            report.Line(file.Key);
            foreach (Reference reference in file)
            {
                string notes = string.Join(", ", reference.Notes);
                report.Line($"  {reference.Place.Line}:{reference.Place.Column}  {reference.Place.LineText}" + (notes.Length > 0 ? $"  [{notes}]" : string.Empty));
            }
        }

        if (visible.Count < references.Count)
        {
            List<string> remaining = [.. references.Skip(visible.Count).GroupBy(r => r.Place.Path).Select(f => $"{f.Key} ({f.Count()})")];
            report.Line(TextReport.MoreLine(references.Count - visible.Count) + " in " + string.Join(", ", remaining.Take(MaxRemainingFiles))
                + (remaining.Count > MaxRemainingFiles ? $" and {remaining.Count - MaxRemainingFiles} more files" : string.Empty));
        }

        AppendUnityHints(report, symbol, codeReferences);
        return report.ToString();
    }

    private async Task<List<Reference>> CollectAsync(Solution solution, ISymbol symbol, bool includeDeclaration, CancellationToken cancellationToken)
    {
        Dictionary<string, Reference> byPlace = new(StringComparer.Ordinal);
        string symbolId = SymbolFormat.GetDocumentationId(symbol);
        IEnumerable<ReferencedSymbol> searched = await SymbolFinder.FindReferencesAsync(symbol, solution, cancellationToken).ConfigureAwait(false);
        IReadOnlyList<ReferencedSymbol> crossProfile = await CrossProfileReferences.FindAsync(solution, symbol, cancellationToken).ConfigureAwait(false);
        foreach (ReferencedSymbol referenced in searched.Concat(crossProfile))
        {
            ISymbol definition = referenced.Definition;
            string? via = IsSameSymbol(definition, symbol, symbolId) ? null : "via " + ShortName(NavigationSymbols.Normalize(definition));
            foreach (ReferenceLocation location in referenced.Locations)
            {
                SyntaxNode? root = await location.Document.GetSyntaxRootAsync(cancellationToken).ConfigureAwait(false);
                // Implicit uses (foreach's GetEnumerator, Deconstruct, a collection initializer's Add) are not listed, but a
                // target-typed new(…) is a creation like new T(…) and only has no type name to point at.
                if (location.IsImplicit && (root is null || !ReferenceUsageClassifier.IsImplicitCreation(root, location.Location.SourceSpan)))
                {
                    continue;
                }

                if (SourcePlace.From(location.Location, solution, _session) is not { } place)
                {
                    continue;
                }

                ReferenceUsage usage = root is null
                    ? ReferenceUsage.Read
                    : ReferenceUsageClassifier.Classify(root, location.Location.SourceSpan, definition is IEventSymbol);
                if (usage == ReferenceUsage.Creation && symbol is not INamedTypeSymbol)
                {
                    usage = ReferenceUsage.Read;
                }

                Reference reference = new(place, usage, via, location.IsCandidateLocation);
                if (!byPlace.TryGetValue(place.Key, out Reference? existing) || IsBetterVia(via, existing.Via))
                {
                    byPlace[place.Key] = reference;
                }
            }
        }

        if (includeDeclaration)
        {
            foreach (SourcePlace place in SourcePlace.OfDeclarations(symbol, solution, _session))
            {
                byPlace[place.Key] = new Reference(place, null, null, false);
            }
        }

        return [.. byPlace.Values
            .OrderBy(r => r.Place.IsGenerated)
            .ThenBy(r => r.Place.Path, StringComparer.Ordinal)
            .ThenBy(r => r.Place.Line)
            .ThenBy(r => r.Place.Column)];
    }

    /// <summary>
    /// Whether a referenced definition is the searched symbol itself (possibly from another project's compilation), one
    /// of its accessors or, for a type, one of its constructors.
    /// </summary>
    private static bool IsSameSymbol(ISymbol definition, ISymbol symbol, string symbolId)
    {
        ISymbol normalized = NavigationSymbols.Normalize(definition);
        if (SymbolFormat.GetDocumentationId(normalized) == symbolId)
        {
            return true;
        }

        return symbol is INamedTypeSymbol && normalized is IMethodSymbol { MethodKind: MethodKind.Constructor or MethodKind.StaticConstructor } constructor
            && SymbolFormat.GetDocumentationId(constructor.ContainingType) == symbolId;
    }

    /// <summary>
    /// Whether a place found through <paramref name="via"/> is labelled better than through <paramref name="existing"/>:
    /// the symbol itself first, then the ordinally first member, so the label does not depend on the search order.
    /// </summary>
    private static bool IsBetterVia(string? via, string? existing) =>
        existing is not null && (via is null || string.CompareOrdinal(via, existing) < 0);

    private static string ShortName(ISymbol symbol) =>
        symbol.ContainingType is { } type ? $"{type.Name}.{symbol.Name}" : symbol.Name;

    private static string Counts(List<Reference> references)
    {
        List<string> parts = [];
        AddCount(parts, references.Count(r => r.Usage == ReferenceUsage.Write), "write");
        AddCount(parts, references.Count(r => r.Usage == ReferenceUsage.Subscribe), "subscription");
        AddCount(parts, references.Count(r => r.Usage == ReferenceUsage.Creation), "creation");
        AddCount(parts, references.Count(r => r.Via is not null), "through a related member");
        AddCount(parts, references.Count(r => r.Usage is null), "declaration");
        return parts.Count == 0 ? string.Empty : " (" + string.Join(", ", parts) + ")";
    }

    private static void AddCount(List<string> parts, int count, string noun)
    {
        if (count > 0)
        {
            parts.Add(noun.Contains(' ', StringComparison.Ordinal) ? $"{count} {noun}" : NavigationFormat.Plural(count, noun));
        }
    }

    private static void AppendUnityHints(TextReport report, ISymbol symbol, int codeReferences)
    {
        switch (symbol)
        {
            case IMethodSymbol method when UnitySymbols.IsUnityMessage(method):
                report.Line("Note: a Unity message; Unity calls it by name, which code references do not show.");
                break;
            case IMethodSymbol { DeclaredAccessibility: Accessibility.Public, IsStatic: false } method
                when codeReferences == 0 && UnitySymbols.IsMonoBehaviour(method.ContainingType):
                report.Line("Note: UnityEvent calls set up in scenes and prefabs call methods by name; check them with find_asset_references.");
                break;
            case IMethodSymbol method when codeReferences == 0 && UnitySymbols.CanReceiveAnimationEvent(method):
                report.Line("Note: AnimationEvents in animation clips call methods by name, private ones too; check them with find_asset_references.");
                break;
            case IFieldSymbol or IPropertySymbol when UnitySymbols.GetSerializedName(symbol) is { } serializedName:
                report.Line($"Note: serialized by Unity as '{serializedName}'; scenes, prefabs and assets may hold its value (find_serialized_field_usages).");
                break;
        }
    }

    /// <summary>One listed place: a reference (with its usage) or, with a <c>null</c> usage, a declaration.</summary>
    private sealed record Reference(SourcePlace Place, ReferenceUsage? Usage, string? Via, bool IsCandidate)
    {
        public IEnumerable<string> Notes
        {
            get
            {
                string? usage = Usage switch
                {
                    null => "declaration",
                    ReferenceUsage.Write => "write",
                    ReferenceUsage.Subscribe => "subscribe",
                    ReferenceUsage.Unsubscribe => "unsubscribe",
                    ReferenceUsage.Creation => "new",
                    ReferenceUsage.Documentation => "doc comment",
                    _ => null,
                };
                if (usage is not null)
                {
                    yield return usage;
                }

                if (Via is not null)
                {
                    yield return Via;
                }

                if (IsCandidate)
                {
                    yield return "candidate";
                }

                if (Place.IsGenerated)
                {
                    yield return "generated";
                }
            }
        }
    }
}
