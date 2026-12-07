using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;
using Unilens.Output;
using Unilens.Projects;
using Unilens.Workspace;

namespace Unilens.Features.Navigation;

/// <summary>
/// Finds the source of a symbol that comes from a package assembly: the package project's <c>Compile</c> items (kept in
/// <see cref="ProjectSpec.Documents"/> although the package is loaded as an assembly) are parsed, syntax only, for the
/// declaration of the symbol's type and member.
/// </summary>
public sealed class PackageSourceLocator
{
    private readonly ProjectSession _session;

    public PackageSourceLocator(ProjectSession session)
    {
        _session = session;
    }

    /// <summary>The package project that produces <paramref name="assembly"/>, or <c>null</c>.</summary>
    public ProjectSpec? FindPackage(IAssemblySymbol assembly) => _session.Model?.FindProjectByAssemblyName(assembly.Name);

    /// <summary>The file of an assembly a project references, relative to the root when under it; <c>null</c> when unknown.</summary>
    public async Task<string?> GetAssemblyFileAsync(Project project, IAssemblySymbol assembly, CancellationToken cancellationToken)
    {
        Compilation? compilation = await project.GetCompilationAsync(cancellationToken).ConfigureAwait(false);
        return compilation?.GetMetadataReference(assembly) is PortableExecutableReference { FilePath: { } path } ? _session.ToRelativePath(path) : null;
    }

    /// <summary>
    /// The places in package sources that declare <paramref name="symbol"/> (every part of a partial type; every overload
    /// with the same parameter count of a member). Empty when the package or the declaration is not found.
    /// </summary>
    public async Task<IReadOnlyList<SourcePlace>> FindAsync(ISymbol symbol, CancellationToken cancellationToken)
    {
        if (symbol.ContainingAssembly is not { } assembly || FindPackage(assembly) is not { } package || package.Documents.IsEmpty)
        {
            return [];
        }

        List<INamedTypeSymbol> typeChain = [];
        for (INamedTypeSymbol? type = symbol as INamedTypeSymbol ?? symbol.ContainingType; type is not null; type = type.ContainingType)
        {
            typeChain.Insert(0, type);
        }

        if (typeChain.Count == 0)
        {
            return [];
        }

        INamedTypeSymbol outer = typeChain[0];
        string ns = outer.ContainingNamespace is { IsGlobalNamespace: false } containing ? containing.ToDisplayString() : string.Empty;
        IEnumerable<string> files = package.Documents
            .OrderBy(path => string.Equals(Path.GetFileNameWithoutExtension(path), outer.Name, StringComparison.OrdinalIgnoreCase) ? 0 : 1);

        List<SourcePlace> places = [];
        foreach (string file in files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string text;
            try
            {
                text = await SharedFiles.ReadAllTextAsync(file, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // Missing or unreadable (a package being updated): it declares nothing this query can show.
                continue;
            }

            if (!text.Contains(outer.Name, StringComparison.Ordinal))
            {
                continue;
            }

            SyntaxTree tree = CSharpSyntaxTree.ParseText(SourceText.From(text), path: file, cancellationToken: cancellationToken);
            SyntaxNode root = await tree.GetRootAsync(cancellationToken).ConfigureAwait(false);
            foreach (BaseTypeDeclarationSyntax declaration in FindTypes(root.DescendantNodes().OfType<BaseTypeDeclarationSyntax>(), typeChain, ns))
            {
                if (symbol is INamedTypeSymbol)
                {
                    places.Add(ToPlace(tree, declaration.Identifier.Span, file));
                    continue;
                }

                places.AddRange(FindMembers(declaration, symbol).Select(span => ToPlace(tree, span, file)));
            }
        }

        return SourcePlace.Distinct(places);
    }

    private static IEnumerable<BaseTypeDeclarationSyntax> FindTypes(IEnumerable<BaseTypeDeclarationSyntax> candidates, List<INamedTypeSymbol> chain, string ns)
    {
        foreach (BaseTypeDeclarationSyntax declaration in candidates)
        {
            if (Matches(declaration, chain[^1]) && MatchesContainers(declaration, chain, ns))
            {
                yield return declaration;
            }
        }
    }

    private static bool Matches(BaseTypeDeclarationSyntax declaration, INamedTypeSymbol type) =>
        declaration.Identifier.ValueText == type.Name
        && (declaration is TypeDeclarationSyntax typed ? typed.TypeParameterList?.Parameters.Count ?? 0 : 0) == type.Arity;

    private static bool MatchesContainers(BaseTypeDeclarationSyntax declaration, List<INamedTypeSymbol> chain, string ns)
    {
        SyntaxNode? current = declaration.Parent;
        for (int index = chain.Count - 2; index >= 0; index--)
        {
            if (current is not BaseTypeDeclarationSyntax container || !Matches(container, chain[index]))
            {
                return false;
            }

            current = current.Parent;
        }

        List<string> names = [];
        for (; current is not null; current = current.Parent)
        {
            if (current is BaseTypeDeclarationSyntax)
            {
                return false;
            }

            if (current is BaseNamespaceDeclarationSyntax namespaceDeclaration)
            {
                names.Insert(0, namespaceDeclaration.Name.ToString());
            }
        }

        return string.Equals(string.Join('.', names).Replace(" ", string.Empty, StringComparison.Ordinal), ns, StringComparison.Ordinal);
    }

    private static IEnumerable<TextSpan> FindMembers(BaseTypeDeclarationSyntax type, ISymbol member)
    {
        if (type is EnumDeclarationSyntax enumDeclaration)
        {
            return enumDeclaration.Members.Where(m => m.Identifier.ValueText == member.Name).Select(m => m.Identifier.Span);
        }

        if (type is not TypeDeclarationSyntax typeDeclaration)
        {
            return [];
        }

        ImmutableArray<IParameterSymbol>? parameters = member switch
        {
            IMethodSymbol method => method.Parameters,
            IPropertySymbol { IsIndexer: true } indexer => indexer.Parameters,
            _ => null,
        };
        List<(TextSpan Span, BaseParameterListSyntax? Parameters)> found = [];
        foreach (MemberDeclarationSyntax declaration in typeDeclaration.Members)
        {
            switch (declaration)
            {
                case MethodDeclarationSyntax method when method.Identifier.ValueText == member.Name:
                    found.Add((method.Identifier.Span, method.ParameterList));
                    break;
                case ConstructorDeclarationSyntax constructor when member is IMethodSymbol { MethodKind: MethodKind.Constructor or MethodKind.StaticConstructor }:
                    found.Add((constructor.Identifier.Span, constructor.ParameterList));
                    break;
                case OperatorDeclarationSyntax @operator when member is IMethodSymbol { MethodKind: MethodKind.UserDefinedOperator }:
                    found.Add((@operator.OperatorToken.Span, @operator.ParameterList));
                    break;
                case PropertyDeclarationSyntax property when property.Identifier.ValueText == member.Name:
                    found.Add((property.Identifier.Span, null));
                    break;
                case IndexerDeclarationSyntax indexer when member is IPropertySymbol { IsIndexer: true }:
                    found.Add((indexer.ThisKeyword.Span, indexer.ParameterList));
                    break;
                case EventDeclarationSyntax @event when @event.Identifier.ValueText == member.Name:
                    found.Add((@event.Identifier.Span, null));
                    break;
                case BaseFieldDeclarationSyntax field:
                    found.AddRange(field.Declaration.Variables.Where(v => v.Identifier.ValueText == member.Name).Select(v => (v.Identifier.Span, (BaseParameterListSyntax?)null)));
                    break;
            }
        }

        if (parameters is not { } wanted)
        {
            return found.Select(f => f.Span);
        }

        // Overloads: the same parameter types as written (int, float, List<T>) first, then the same count, then any.
        List<TextSpan> sameTypes = [.. found.Where(f => f.Parameters is { } list && list.Parameters.Count == wanted.Length
            && list.Parameters.Zip(wanted).All(p => SameType(p.First.Type, p.Second.Type))).Select(f => f.Span)];
        if (sameTypes.Count > 0)
        {
            return sameTypes;
        }

        List<TextSpan> sameCount = [.. found.Where(f => f.Parameters?.Parameters.Count == wanted.Length).Select(f => f.Span)];
        return sameCount.Count > 0 ? sameCount : found.Select(f => f.Span);
    }

    private static bool SameType(TypeSyntax? written, ITypeSymbol type)
    {
        if (written is null)
        {
            return false;
        }

        string text = written.ToString().Replace(" ", string.Empty, StringComparison.Ordinal);
        string minimal = type.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat).Replace(" ", string.Empty, StringComparison.Ordinal);
        string full = type.ToDisplayString(SymbolDisplayFormat.CSharpErrorMessageFormat).Replace(" ", string.Empty, StringComparison.Ordinal);
        return text == minimal || text == full || full.EndsWith("." + text, StringComparison.Ordinal);
    }

    private SourcePlace ToPlace(SyntaxTree tree, TextSpan span, string file)
    {
        FileLinePositionSpan lineSpan = tree.GetLineSpan(span);
        SourceText text = tree.GetText();
        int line = lineSpan.StartLinePosition.Line;
        return new SourcePlace(_session.ToRelativePath(file), line + 1, lineSpan.StartLinePosition.Character + 1, TextReport.TrimLineText(text.Lines[line].ToString()), IsGenerated: false);
    }
}
