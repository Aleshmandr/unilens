using Microsoft.CodeAnalysis;
using Unilens.Output;
using Unilens.Symbols;
using Unilens.Workspace;

namespace Unilens.Features.Navigation;

/// <summary>
/// <c>go_to_definition</c>: every declaration of a symbol (all parts of a partial type, both halves of a partial
/// method). A symbol from an assembly is reported with its assembly file and, for a package, the package's source file.
/// </summary>
public sealed class DefinitionFinder
{
    private const int MaxPlaces = 50;

    private readonly ProjectSession _session;
    private readonly SymbolResolver _resolver;
    private readonly PackageSourceLocator _packages;

    public DefinitionFinder(ProjectSession session, SymbolResolver resolver, PackageSourceLocator packages)
    {
        _session = session;
        _resolver = resolver;
        _packages = packages;
    }

    /// <summary>Resolves the query and lists the declarations.</summary>
    public async Task<string> FindAsync(Solution solution, SymbolQuery query, CancellationToken cancellationToken)
    {
        (SymbolResolution.Found? found, string? failure) = await NavigationSymbols.ResolveAsync(_resolver, solution, query, cancellationToken).ConfigureAwait(false);
        if (found is null)
        {
            return failure!;
        }

        ISymbol symbol = found.Symbol;
        TextReport report = new(_session);
        if (NavigationSymbols.IsInSource(symbol))
        {
            List<(SourcePlace Place, string? Note)> places = GetSourcePlaces(symbol, solution);
            bool partial = places.Count > 1 && symbol is INamedTypeSymbol or IMethodSymbol or IPropertySymbol;
            report.Line($"{NavigationSymbols.Describe(symbol)}: {NavigationFormat.Plural(places.Count, "declaration")}{(partial ? " (partial)" : string.Empty)}");
            report.List(places, MaxPlaces, (r, p) => NavigationFormat.AppendPlace(r, p.Place, p.Note));
            return report.ToString();
        }

        await AppendMetadataAsync(report, symbol, found.Project, cancellationToken).ConfigureAwait(false);
        return report.ToString();
    }

    /// <summary>
    /// Appends where a symbol from an assembly comes from: the assembly and its file, then the package source file when
    /// one declares it.
    /// </summary>
    internal async Task AppendMetadataAsync(TextReport report, ISymbol symbol, Project project, CancellationToken cancellationToken)
    {
        IAssemblySymbol? assembly = symbol.ContainingAssembly;
        if (assembly is null)
        {
            report.Line($"{NavigationSymbols.Describe(symbol)} has no source or assembly location.");
            return;
        }

        string? file = await _packages.GetAssemblyFileAsync(project, assembly, cancellationToken).ConfigureAwait(false);
        report.Line($"{NavigationSymbols.Describe(symbol)} is in assembly {assembly.Name} (metadata{(file is null ? string.Empty : ": " + file)})");
        if (_packages.FindPackage(assembly) is not { } package)
        {
            report.Line("No package of this project builds that assembly, so there is no source to show.");
            return;
        }

        IReadOnlyList<SourcePlace> places = await _packages.FindAsync(symbol, cancellationToken).ConfigureAwait(false);
        if (places.Count == 0)
        {
            report.Line($"Package project {package.Name}: no source file of it declares the symbol.");
            return;
        }

        report.Line($"Source in package project {package.Name} (read only, not loaded):");
        report.List(places.ToList(), MaxPlaces, (r, p) => NavigationFormat.AppendPlace(r, p));
    }

    private List<(SourcePlace Place, string? Note)> GetSourcePlaces(ISymbol symbol, Solution solution)
    {
        IMethodSymbol? definitionPart = symbol switch
        {
            IMethodSymbol { PartialImplementationPart: not null } method => method,
            IMethodSymbol { PartialDefinitionPart: { } definition } => definition,
            _ => null,
        };
        string? NoteOf(SourcePlace place)
        {
            if (definitionPart is null)
            {
                return null;
            }

            bool isDefinition = definitionPart.Locations.Any(l => SourcePlace.From(l, solution, _session)?.Key == place.Key);
            return isDefinition ? "partial declaration" : "implementation";
        }

        return [.. SourcePlace.OfDeclarations(symbol, solution, _session).Select(p => (p, NoteOf(p)))];
    }
}
