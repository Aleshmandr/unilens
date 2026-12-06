using Microsoft.CodeAnalysis;
using Unilens.Projects;
using Unilens.Symbols;
using Unilens.Workspace;

namespace Unilens.Features.Refactoring;

/// <summary>Which symbols a refactoring may change: declared in the project's own, editable source.</summary>
public static class RefactoringTargets
{
    /// <summary>
    /// The symbol a refactoring acts on for a resolved symbol: a property or event for its accessor, the property for its
    /// compiler-generated backing field, and the original definition of a constructed generic.
    /// </summary>
    public static ISymbol Normalize(ISymbol symbol)
    {
        symbol = symbol.OriginalDefinition;
        return symbol switch
        {
            IMethodSymbol { AssociatedSymbol: IPropertySymbol or IEventSymbol } accessor => accessor.AssociatedSymbol!,
            IFieldSymbol { AssociatedSymbol: IPropertySymbol property } => property,
            _ => symbol,
        };
    }

    /// <summary>A one-phrase description: <c>field Arena.Enemy.health</c>.</summary>
    public static string Describe(ISymbol symbol) =>
        $"{SymbolFormat.GetKind(symbol)} {(symbol is ILocalSymbol or IParameterSymbol or ITypeParameterSymbol ? symbol.Name : SymbolFormat.GetQualifiedName(symbol))}";

    /// <summary>
    /// Why the symbol cannot be changed (declared in an assembly, a package, generated code or by the compiler), or
    /// <c>null</c> when every declaration is in an editable source document.
    /// </summary>
    public static string? CheckEditable(ISymbol symbol, Solution solution, ProjectSession session, string action)
    {
        string what = Describe(symbol);
        if (symbol.IsImplicitlyDeclared)
        {
            return $"Cannot {action} {what}: the compiler generates it.";
        }

        List<Location> locations = [.. symbol.Locations.Where(l => l.IsInSource)];
        if (locations.Count == 0)
        {
            string assembly = symbol.ContainingAssembly?.Name ?? "an assembly";
            return $"Cannot {action} {what}: it is declared in {assembly} (metadata), not in this project's source.";
        }

        foreach (Location location in locations)
        {
            string path = location.SourceTree!.FilePath;
            if (solution.GetDocumentIdsWithFilePath(path).IsEmpty)
            {
                return $"Cannot {action} {what}: it is declared in generated code ({session.ToRelativePath(path)}).";
            }

            if (IsReadOnly(solution, session, path))
            {
                return $"Cannot {action} {what}: it is declared in a package ({session.ToRelativePath(path)}); packages are read-only.";
            }
        }

        return null;
    }

    /// <summary>Whether a file belongs only to package projects, which Unity owns and refactorings must not edit.</summary>
    public static bool IsReadOnly(Solution solution, ProjectSession session, string path) =>
        solution.GetDocumentIdsWithFilePath(path).All(id => session.GetProjectKind(id.ProjectId) == ProjectKind.Package);

    /// <summary>The members the symbol overrides or implements, through the whole chain.</summary>
    public static IEnumerable<ISymbol> GetOverriddenAndImplemented(ISymbol symbol)
    {
        for (ISymbol? overridden = GetOverridden(symbol); overridden is not null; overridden = GetOverridden(overridden))
        {
            yield return overridden;
        }

        foreach (ISymbol member in GetExplicitImplementations(symbol))
        {
            yield return member;
        }

        if (symbol.ContainingType is not { } type || symbol is INamedTypeSymbol)
        {
            yield break;
        }

        foreach (INamedTypeSymbol @interface in type.AllInterfaces)
        {
            foreach (ISymbol member in @interface.GetMembers(symbol.Name))
            {
                if (SymbolEqualityComparer.Default.Equals(type.FindImplementationForInterfaceMember(member), symbol))
                {
                    yield return member;
                }
            }
        }
    }

    private static ISymbol? GetOverridden(ISymbol symbol) => symbol switch
    {
        IMethodSymbol method => method.OverriddenMethod,
        IPropertySymbol property => property.OverriddenProperty,
        IEventSymbol @event => @event.OverriddenEvent,
        _ => null,
    };

    private static IEnumerable<ISymbol> GetExplicitImplementations(ISymbol symbol) => symbol switch
    {
        IMethodSymbol method => method.ExplicitInterfaceImplementations,
        IPropertySymbol property => property.ExplicitInterfaceImplementations,
        IEventSymbol @event => @event.ExplicitInterfaceImplementations,
        _ => [],
    };
}
