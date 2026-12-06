using Microsoft.CodeAnalysis;
using Unilens.Workspace;

namespace Unilens.Symbols;

/// <summary>
/// Compact text for symbols in tool output. (Named to avoid clashing with Roslyn's <c>SymbolDisplay</c>.)
/// </summary>
public static class SymbolFormat
{
    /// <summary>Signature with containing types, return type and parameters: <c>void Player.TakeDamage(int amount)</c>.</summary>
    public static readonly SymbolDisplayFormat SignatureFormat = new(
        globalNamespaceStyle: SymbolDisplayGlobalNamespaceStyle.Omitted,
        typeQualificationStyle: SymbolDisplayTypeQualificationStyle.NameAndContainingTypes,
        genericsOptions: SymbolDisplayGenericsOptions.IncludeTypeParameters | SymbolDisplayGenericsOptions.IncludeVariance,
        memberOptions: SymbolDisplayMemberOptions.IncludeParameters
            | SymbolDisplayMemberOptions.IncludeContainingType
            | SymbolDisplayMemberOptions.IncludeType
            | SymbolDisplayMemberOptions.IncludeRef
            | SymbolDisplayMemberOptions.IncludeExplicitInterface
            | SymbolDisplayMemberOptions.IncludeConstantValue,
        delegateStyle: SymbolDisplayDelegateStyle.NameAndSignature,
        extensionMethodStyle: SymbolDisplayExtensionMethodStyle.StaticMethod,
        parameterOptions: SymbolDisplayParameterOptions.IncludeType
            | SymbolDisplayParameterOptions.IncludeName
            | SymbolDisplayParameterOptions.IncludeParamsRefOut
            | SymbolDisplayParameterOptions.IncludeDefaultValue
            | SymbolDisplayParameterOptions.IncludeExtensionThis,
        propertyStyle: SymbolDisplayPropertyStyle.ShowReadWriteDescriptor,
        kindOptions: SymbolDisplayKindOptions.IncludeTypeKeyword,
        miscellaneousOptions: SymbolDisplayMiscellaneousOptions.UseSpecialTypes
            | SymbolDisplayMiscellaneousOptions.EscapeKeywordIdentifiers
            | SymbolDisplayMiscellaneousOptions.IncludeNullableReferenceTypeModifier);

    /// <summary>Fully qualified name without parameters: <c>Game.Player.TakeDamage</c>, <c>Game.Pool&lt;T&gt;</c>.</summary>
    public static readonly SymbolDisplayFormat QualifiedNameFormat = new(
        globalNamespaceStyle: SymbolDisplayGlobalNamespaceStyle.Omitted,
        typeQualificationStyle: SymbolDisplayTypeQualificationStyle.NameAndContainingTypesAndNamespaces,
        genericsOptions: SymbolDisplayGenericsOptions.IncludeTypeParameters,
        memberOptions: SymbolDisplayMemberOptions.IncludeContainingType | SymbolDisplayMemberOptions.IncludeExplicitInterface,
        miscellaneousOptions: SymbolDisplayMiscellaneousOptions.UseSpecialTypes | SymbolDisplayMiscellaneousOptions.EscapeKeywordIdentifiers);

    /// <summary>The signature: <c>void Player.TakeDamage(int amount)</c>, <c>class Game.Player</c> is shown as <c>class Player</c>.</summary>
    public static string GetSignature(ISymbol symbol) => symbol.ToDisplayString(SignatureFormat);

    /// <summary>The fully qualified name without parameters: <c>Game.Player.TakeDamage</c>.</summary>
    public static string GetQualifiedName(ISymbol symbol) => symbol.ToDisplayString(QualifiedNameFormat);

    /// <summary>
    /// The documentation comment id (<c>M:Game.Player.TakeDamage(System.Int32)</c>), which addresses one overload
    /// exactly; the qualified name for symbols that have none (locals, parameters).
    /// </summary>
    public static string GetDocumentationId(ISymbol symbol) =>
        symbol.GetDocumentationCommentId() ?? GetQualifiedName(symbol);

    /// <summary>
    /// A lower-case kind word: <c>class</c>, <c>struct</c>, <c>record</c>, <c>record struct</c>, <c>interface</c>,
    /// <c>enum</c>, <c>delegate</c>, <c>method</c>, <c>constructor</c>, <c>destructor</c>, <c>operator</c>,
    /// <c>property</c>, <c>indexer</c>, <c>field</c>, <c>constant</c>, <c>enum member</c>, <c>event</c>,
    /// <c>namespace</c>, <c>local</c>, <c>parameter</c>, <c>type parameter</c>.
    /// </summary>
    public static string GetKind(ISymbol symbol)
    {
        return symbol switch
        {
            INamedTypeSymbol type => type.TypeKind switch
            {
                TypeKind.Class when type.IsRecord => "record",
                TypeKind.Struct when type.IsRecord => "record struct",
                TypeKind.Class => "class",
                TypeKind.Struct => "struct",
                TypeKind.Interface => "interface",
                TypeKind.Enum => "enum",
                TypeKind.Delegate => "delegate",
                _ => "type",
            },
            IMethodSymbol method => method.MethodKind switch
            {
                MethodKind.Constructor or MethodKind.StaticConstructor => "constructor",
                MethodKind.Destructor => "destructor",
                MethodKind.UserDefinedOperator or MethodKind.Conversion => "operator",
                MethodKind.PropertyGet or MethodKind.PropertySet => "accessor",
                MethodKind.EventAdd or MethodKind.EventRemove => "accessor",
                MethodKind.LocalFunction => "local function",
                _ => "method",
            },
            IPropertySymbol property => property.IsIndexer ? "indexer" : "property",
            IFieldSymbol field => field.ContainingType?.TypeKind == TypeKind.Enum ? "enum member" : field.IsConst ? "constant" : "field",
            IEventSymbol => "event",
            INamespaceSymbol => "namespace",
            ILocalSymbol => "local",
            IParameterSymbol => "parameter",
            ITypeParameterSymbol => "type parameter",
            _ => symbol.Kind.ToString().ToLowerInvariant(),
        };
    }

    /// <summary>
    /// The source declaration that names a symbol: of several (a partial type), the one in the first file by path, so it
    /// does not depend on the order of the documents (which changes when files are removed and added again).
    /// <c>null</c> for a symbol from an assembly.
    /// </summary>
    public static Location? GetSourceLocation(ISymbol symbol)
    {
        Location? best = null;
        foreach (Location location in symbol.Locations)
        {
            if (!location.IsInSource)
            {
                continue;
            }

            if (best is null)
            {
                best = location;
                continue;
            }

            int byPath = string.CompareOrdinal(location.SourceTree?.FilePath, best.SourceTree?.FilePath);
            if (byPath < 0 || (byPath == 0 && location.SourceSpan.Start < best.SourceSpan.Start))
            {
                best = location;
            }
        }

        return best;
    }

    /// <summary>
    /// Where a symbol is declared: <c>Assets/Scripts/Player.cs:12:18</c> for source (see <see cref="GetSourceLocation"/>),
    /// or <c>UnityEngine.CoreModule (metadata)</c> for a symbol from an assembly.
    /// </summary>
    public static string GetLocation(ISymbol symbol, ProjectSession session)
    {
        Location? location = GetSourceLocation(symbol);
        if (location is not null)
        {
            return FormatLocation(location, session);
        }

        return symbol.ContainingAssembly is { } assembly ? $"{assembly.Name} (metadata)" : "(no location)";
    }

    /// <summary>A source location as <c>path:line:col</c> (relative path, 1-based); empty for a location outside source.</summary>
    public static string FormatLocation(Location location, ProjectSession session)
    {
        FileLinePositionSpan span = location.GetLineSpan();
        if (!span.IsValid || string.IsNullOrEmpty(span.Path))
        {
            return string.Empty;
        }

        return $"{session.ToRelativePath(span.Path)}:{span.StartLinePosition.Line + 1}:{span.StartLinePosition.Character + 1}";
    }

    /// <summary>One line describing a candidate: <c>method  void Player.TakeDamage(int amount)  M:Game.Player.TakeDamage(System.Int32)</c>.</summary>
    public static string DescribeCandidate(ISymbol symbol) =>
        $"{GetKind(symbol)}  {GetSignature(symbol)}  {GetDocumentationId(symbol)}";
}
