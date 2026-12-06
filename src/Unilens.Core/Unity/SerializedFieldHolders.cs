using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.FindSymbols;
using Unilens.Symbols;

namespace Unilens.Unity;

/// <summary>Where Unity stores the fields of a <c>[Serializable]</c> type: inside the scripts whose serialized fields hold it.</summary>
public static class SerializedFieldHolders
{
    /// <summary>
    /// The serialized fields of Unity scripts that hold <paramref name="type"/> (a <c>[Serializable]</c> class or struct)
    /// by value, directly or through other <c>[Serializable]</c> types up to <paramref name="depth"/> levels: the script
    /// type and the path of serialized names from the script to the type (<c>stats</c>, <c>loadout.stats</c>).
    /// </summary>
    public static async Task<List<(INamedTypeSymbol Owner, string Path)>> FindAsync(Solution solution, INamedTypeSymbol type, int depth, CancellationToken cancellationToken)
    {
        List<(INamedTypeSymbol Owner, string Path)> owners = [];
        HashSet<string> seen = new(StringComparer.Ordinal);
        // A field typed as a subclass holds the fields the subclass inherits.
        List<IFieldSymbol> holding = [];
        foreach (INamedTypeSymbol held in await WithDerivedClassesAsync(solution, type, cancellationToken).ConfigureAwait(false))
        {
            holding.AddRange(await FindHoldingFieldsAsync(solution, held, cancellationToken).ConfigureAwait(false));
        }

        foreach (IFieldSymbol field in holding)
        {
            string name = UnitySymbols.GetSerializedName(field)!;
            if (UnitySymbols.IsUnityObject(field.ContainingType))
            {
                if (seen.Add(SymbolFormat.GetDocumentationId(field)))
                {
                    owners.Add((field.ContainingType, name));
                }
            }
            else if (depth > 1)
            {
                foreach ((INamedTypeSymbol owner, string path) in await FindAsync(solution, field.ContainingType, depth - 1, cancellationToken).ConfigureAwait(false))
                {
                    if (seen.Add(SymbolFormat.GetDocumentationId(owner) + "|" + path + "." + name))
                    {
                        owners.Add((owner, path + "." + name));
                    }
                }
            }
        }

        return [.. owners.OrderBy(o => o.Owner.Name, StringComparer.Ordinal).ThenBy(o => o.Path, StringComparer.Ordinal)];
    }

    /// <summary>
    /// The classes whose <c>[SerializeReference]</c> records hold the fields of <paramref name="type"/>: the type and the
    /// classes derived from it that Unity can store that way (<c>[Serializable]</c>, not abstract, not Unity objects).
    /// </summary>
    public static async Task<List<INamedTypeSymbol>> FindSerializeReferenceTypesAsync(Solution solution, INamedTypeSymbol type, CancellationToken cancellationToken) =>
        [.. (await WithDerivedClassesAsync(solution, type, cancellationToken).ConfigureAwait(false))
            .Where(t => t is { TypeKind: TypeKind.Class, IsAbstract: false, IsStatic: false } && !UnitySymbols.IsUnityObject(t) && UnitySymbols.IsSerializableType(t))];

    private static async Task<List<INamedTypeSymbol>> WithDerivedClassesAsync(Solution solution, INamedTypeSymbol type, CancellationToken cancellationToken)
    {
        List<INamedTypeSymbol> types = [type.OriginalDefinition];
        if (type.TypeKind == TypeKind.Class && !type.IsSealed)
        {
            IEnumerable<INamedTypeSymbol> derived = await SymbolFinder.FindDerivedClassesAsync(type.OriginalDefinition, solution, transitive: true, cancellationToken: cancellationToken).ConfigureAwait(false);
            types.AddRange(derived.Where(UnitySymbols.IsSerializableType).OrderBy(t => t.Name, StringComparer.Ordinal));
        }

        return types;
    }

    // Serialized fields whose type is the type, an array of it or a List of it.
    private static async Task<List<IFieldSymbol>> FindHoldingFieldsAsync(Solution solution, INamedTypeSymbol type, CancellationToken cancellationToken)
    {
        string typeId = SymbolFormat.GetDocumentationId(type.OriginalDefinition);
        Dictionary<string, IFieldSymbol> fields = new(StringComparer.Ordinal);
        IEnumerable<ReferencedSymbol> references = await SymbolFinder.FindReferencesAsync(type.OriginalDefinition, solution, cancellationToken).ConfigureAwait(false);
        foreach (ReferenceLocation location in references.SelectMany(r => r.Locations))
        {
            if (await location.Document.GetSyntaxRootAsync(cancellationToken).ConfigureAwait(false) is not { } root
                || await location.Document.GetSemanticModelAsync(cancellationToken).ConfigureAwait(false) is not { } model)
            {
                continue;
            }

            SyntaxNode node = root.FindNode(location.Location.SourceSpan);
            IEnumerable<ISymbol?> declared = node.FirstAncestorOrSelf<FieldDeclarationSyntax>() is { } fieldDeclaration
                ? fieldDeclaration.Declaration.Variables.Select(v => model.GetDeclaredSymbol(v, cancellationToken))
                : node.FirstAncestorOrSelf<PropertyDeclarationSyntax>() is { } propertyDeclaration
                    ? [model.GetDeclaredSymbol(propertyDeclaration, cancellationToken) is IPropertySymbol property ? UnitySymbols.GetSerializedBackingField(property) : null]
                    : [];
            foreach (IFieldSymbol field in declared.OfType<IFieldSymbol>())
            {
                if (UnitySymbols.GetSerializedName(field) is not null && SymbolFormat.GetDocumentationId(ElementType(field.Type).OriginalDefinition) == typeId)
                {
                    fields.TryAdd(SymbolFormat.GetDocumentationId(field), field);
                }
            }
        }

        return [.. fields.Values];
    }

    private static ITypeSymbol ElementType(ITypeSymbol type) => type switch
    {
        IArrayTypeSymbol array => array.ElementType,
        INamedTypeSymbol { IsGenericType: true, TypeArguments.Length: 1 } list when list.OriginalDefinition.ToDisplayString() == "System.Collections.Generic.List<T>" => list.TypeArguments[0],
        _ => type,
    };
}
