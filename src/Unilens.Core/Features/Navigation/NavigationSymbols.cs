using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Unilens.Symbols;

namespace Unilens.Features.Navigation;

/// <summary>Symbol helpers shared by the navigation services: resolution, normalization, kinds and short display.</summary>
public static class NavigationSymbols
{
    /// <summary>The kind filters <see cref="MatchesKind"/> accepts; the same words as <see cref="SymbolQuery.Kind"/>.</summary>
    public static readonly IReadOnlyList<string> Kinds =
        ["type", "class", "struct", "interface", "enum", "delegate", "record", "method", "constructor", "property", "field", "event", "namespace", "member"];

    /// <summary>A member signature without its containing type: <c>void TakeDamage(int amount)</c>, <c>class Player</c>.</summary>
    public static readonly SymbolDisplayFormat MemberFormat =
        SymbolFormat.SignatureFormat.RemoveMemberOptions(SymbolDisplayMemberOptions.IncludeContainingType);

    /// <summary>
    /// A short member signature for trees: parameter types without names or defaults,
    /// <c>void Player.TakeDamage(int, string)</c>.
    /// </summary>
    public static readonly SymbolDisplayFormat CompactFormat = SymbolFormat.SignatureFormat
        .RemoveParameterOptions(SymbolDisplayParameterOptions.IncludeName | SymbolDisplayParameterOptions.IncludeDefaultValue);

    /// <summary>A type name as written in code, without namespace: <c>List&lt;Stats&gt;</c>, <c>Outer.Inner</c>.</summary>
    public static readonly SymbolDisplayFormat TypeNameFormat = new(
        globalNamespaceStyle: SymbolDisplayGlobalNamespaceStyle.Omitted,
        typeQualificationStyle: SymbolDisplayTypeQualificationStyle.NameAndContainingTypes,
        genericsOptions: SymbolDisplayGenericsOptions.IncludeTypeParameters,
        miscellaneousOptions: SymbolDisplayMiscellaneousOptions.UseSpecialTypes
            | SymbolDisplayMiscellaneousOptions.EscapeKeywordIdentifiers
            | SymbolDisplayMiscellaneousOptions.IncludeNullableReferenceTypeModifier);

    /// <summary>
    /// Resolves a query; on success returns the symbol and project, otherwise the text to return to the agent
    /// (<see cref="SymbolResolver.FormatFailure"/>).
    /// </summary>
    public static async Task<(SymbolResolution.Found? Found, string? Failure)> ResolveAsync(
        SymbolResolver resolver, Solution solution, SymbolQuery query, CancellationToken cancellationToken)
    {
        SymbolResolution resolution = await resolver.ResolveAsync(solution, query, cancellationToken).ConfigureAwait(false);
        return resolution is SymbolResolution.Found found ? (found, null) : (null, resolver.FormatFailure(resolution));
    }

    /// <summary><c>method void Player.TakeDamage(int amount)</c>: the kind word and the signature.</summary>
    public static string Describe(ISymbol symbol) => $"{SymbolFormat.GetKind(symbol)} {Display(symbol)}";

    /// <summary><c>method void Player.TakeDamage(int, string)</c>: the kind word and the compact signature.</summary>
    public static string DescribeCompact(ISymbol symbol) =>
        symbol is IMethodSymbol or IPropertySymbol { IsIndexer: true }
            ? $"{SymbolFormat.GetKind(symbol)} {symbol.ToDisplayString(CompactFormat)}"
            : Describe(symbol);

    /// <summary>
    /// The signature for output: types with their namespace (<c>class Game.Player</c>), members as
    /// <see cref="SymbolFormat.GetSignature"/> does (<c>void Player.TakeDamage(int amount)</c>).
    /// </summary>
    public static string Display(ISymbol symbol) => symbol switch
    {
        INamedTypeSymbol or INamespaceSymbol => SymbolFormat.GetQualifiedName(symbol),
        _ => SymbolFormat.GetSignature(symbol),
    };

    /// <summary>
    /// The symbol to report: the original definition of a generic instance, the extension method itself rather than
    /// its reduced form, the property or event of an accessor, and the member that contains a lambda.
    /// </summary>
    public static ISymbol Normalize(ISymbol symbol)
    {
        ISymbol current = symbol;
        while (current is IMethodSymbol { MethodKind: MethodKind.AnonymousFunction } && current.ContainingSymbol is { } container)
        {
            current = container;
        }

        current = current switch
        {
            IMethodSymbol { ReducedFrom: { } reduced } => reduced,
            IMethodSymbol { AssociatedSymbol: { } associated } method when method.MethodKind is MethodKind.PropertyGet or MethodKind.PropertySet
                or MethodKind.EventAdd or MethodKind.EventRemove or MethodKind.EventRaise => associated,
            _ => current,
        };
        return current.OriginalDefinition;
    }

    /// <summary>Whether the symbol is declared in source (in a loaded project).</summary>
    public static bool IsInSource(ISymbol symbol) => symbol.Locations.Any(l => l.IsInSource);

    /// <summary>
    /// The source locations of every part of a symbol: the parts of a partial type, both halves of a partial method or
    /// property.
    /// </summary>
    public static IEnumerable<Location> GetDeclarationLocations(ISymbol symbol)
    {
        IEnumerable<ISymbol?> parts = symbol switch
        {
            IMethodSymbol method => [method, method.PartialDefinitionPart, method.PartialImplementationPart],
            IPropertySymbol property => [property, property.PartialDefinitionPart, property.PartialImplementationPart],
            _ => [symbol],
        };
        return parts.OfType<ISymbol>().SelectMany(p => p.Locations).Where(l => l.IsInSource);
    }

    /// <summary>Whether <paramref name="symbol"/> passes a kind filter (one of <see cref="Kinds"/>; empty passes all).</summary>
    public static bool MatchesKind(ISymbol symbol, string? kind)
    {
        if (string.IsNullOrWhiteSpace(kind))
        {
            return true;
        }

        return kind.Trim().ToLowerInvariant() switch
        {
            "type" => symbol is INamedTypeSymbol,
            "class" => symbol is INamedTypeSymbol { TypeKind: TypeKind.Class },
            "struct" => symbol is INamedTypeSymbol { TypeKind: TypeKind.Struct },
            "interface" => symbol is INamedTypeSymbol { TypeKind: TypeKind.Interface },
            "enum" => symbol is INamedTypeSymbol { TypeKind: TypeKind.Enum },
            "delegate" => symbol is INamedTypeSymbol { TypeKind: TypeKind.Delegate },
            "record" => symbol is INamedTypeSymbol { IsRecord: true },
            "method" => symbol is IMethodSymbol { MethodKind: not (MethodKind.Constructor or MethodKind.StaticConstructor) },
            "constructor" => symbol is IMethodSymbol { MethodKind: MethodKind.Constructor or MethodKind.StaticConstructor },
            "property" => symbol is IPropertySymbol,
            "field" => symbol is IFieldSymbol,
            "event" => symbol is IEventSymbol,
            "namespace" => symbol is INamespaceSymbol,
            "member" => symbol is IMethodSymbol or IPropertySymbol or IFieldSymbol or IEventSymbol,
            _ => false,
        };
    }

    /// <summary>Whether <paramref name="kind"/> is empty or one of <see cref="Kinds"/>.</summary>
    public static bool IsKnownKind(string? kind) =>
        string.IsNullOrWhiteSpace(kind) || Kinds.Contains(kind.Trim().ToLowerInvariant());

    /// <summary>Accessibility and modifiers as C# writes them: <c>public static</c>, <c>protected override sealed</c>.</summary>
    public static string GetModifiers(ISymbol symbol)
    {
        List<string> parts = [];
        string accessibility = symbol.DeclaredAccessibility switch
        {
            Accessibility.Public => "public",
            Accessibility.Internal => "internal",
            Accessibility.Private => "private",
            Accessibility.Protected => "protected",
            Accessibility.ProtectedOrInternal => "protected internal",
            Accessibility.ProtectedAndInternal => "private protected",
            _ => string.Empty,
        };
        if (accessibility.Length > 0)
        {
            parts.Add(accessibility);
        }

        bool inInterface = symbol.ContainingType?.TypeKind == TypeKind.Interface;
        bool isType = symbol is INamedTypeSymbol;
        bool isClass = symbol is INamedTypeSymbol { TypeKind: TypeKind.Class };
        if (symbol.IsStatic && symbol is not IFieldSymbol { IsConst: true } && symbol.ContainingType?.TypeKind != TypeKind.Enum)
        {
            parts.Add("static");
        }

        if (symbol.IsAbstract && !inInterface && (!isType || isClass))
        {
            parts.Add("abstract");
        }

        if (symbol.IsVirtual)
        {
            parts.Add("virtual");
        }

        if (symbol.IsOverride)
        {
            parts.Add("override");
        }

        if (symbol.IsSealed && (isClass ? !symbol.IsStatic : symbol.IsOverride))
        {
            parts.Add("sealed");
        }

        switch (symbol)
        {
            case IFieldSymbol { IsConst: true } field when field.ContainingType?.TypeKind != TypeKind.Enum:
                parts.Add("const");
                break;
            case IFieldSymbol { IsReadOnly: true }:
                parts.Add("readonly");
                break;
            case IMethodSymbol { IsAsync: true }:
                parts.Add("async");
                break;
            case INamedTypeSymbol { IsReadOnly: true, TypeKind: TypeKind.Struct }:
                parts.Add("readonly");
                break;
        }

        if (symbol.IsExtern)
        {
            parts.Add("extern");
        }

        if (IsPartial(symbol))
        {
            parts.Add("partial");
        }

        return string.Join(' ', parts);
    }

    /// <summary>Whether a type or member is declared <c>partial</c>.</summary>
    public static bool IsPartial(ISymbol symbol) =>
        symbol.DeclaringSyntaxReferences.Any(r => r.GetSyntax() is MemberDeclarationSyntax member
            && member.Modifiers.Any(m => m.IsKind(SyntaxKind.PartialKeyword)))
        || symbol is IMethodSymbol { PartialDefinitionPart: not null } or IMethodSymbol { PartialImplementationPart: not null };

    /// <summary>
    /// The base list as code would write it, without namespaces: <c>MonoBehaviour, IDamageable</c>. Implicit bases
    /// (<c>object</c>, <c>ValueType</c>, <c>Enum</c>) are left out. Empty when there are none.
    /// </summary>
    public static string GetBaseList(INamedTypeSymbol type)
    {
        List<string> parts = [];
        if (type.TypeKind == TypeKind.Class && type.BaseType is { SpecialType: not SpecialType.System_Object } baseType)
        {
            parts.Add(baseType.ToDisplayString(TypeNameFormat));
        }

        if (type.TypeKind == TypeKind.Enum && type.EnumUnderlyingType is { SpecialType: not SpecialType.System_Int32 } underlying)
        {
            parts.Add(underlying.ToDisplayString(TypeNameFormat));
        }

        parts.AddRange(type.Interfaces.Select(i => i.ToDisplayString(TypeNameFormat)));
        return string.Join(", ", parts);
    }

    /// <summary>The interface members <paramref name="member"/> implements, implicitly or explicitly.</summary>
    public static IEnumerable<ISymbol> GetImplementedInterfaceMembers(ISymbol member)
    {
        if (member.ContainingType is not { } type || member is INamedTypeSymbol)
        {
            yield break;
        }

        foreach (INamedTypeSymbol @interface in type.AllInterfaces)
        {
            foreach (ISymbol interfaceMember in @interface.GetMembers(member.Name).Concat(ExplicitTargets(member)).Distinct(SymbolEqualityComparer.Default))
            {
                if (interfaceMember.ContainingType is { } owner && SymbolEqualityComparer.Default.Equals(owner, @interface)
                    && SymbolEqualityComparer.Default.Equals(type.FindImplementationForInterfaceMember(interfaceMember), member))
                {
                    yield return interfaceMember;
                }
            }
        }
    }

    /// <summary>The member that <paramref name="member"/> overrides, or <c>null</c>.</summary>
    public static ISymbol? GetOverridden(ISymbol member) => member switch
    {
        IMethodSymbol method => method.OverriddenMethod,
        IPropertySymbol property => property.OverriddenProperty,
        IEventSymbol @event => @event.OverriddenEvent,
        _ => null,
    };

    private static IEnumerable<ISymbol> ExplicitTargets(ISymbol member) => member switch
    {
        IMethodSymbol method => method.ExplicitInterfaceImplementations,
        IPropertySymbol property => property.ExplicitInterfaceImplementations,
        IEventSymbol @event => @event.ExplicitInterfaceImplementations,
        _ => [],
    };
}
