using System.Collections.Immutable;
using System.Globalization;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Unilens.Output;
using Unilens.Symbols;
using Unilens.Workspace;

namespace Unilens.Features.Navigation;

/// <summary>
/// <c>file_outline</c>: the namespaces, types and members a file declares as an indented tree with line numbers and short
/// signatures, marking Unity component and asset types, serialized fields and Unity messages.
/// </summary>
public sealed class FileOutline
{
    private const int MaxEnumMembersInline = 12;

    private readonly ProjectSession _session;

    public FileOutline(ProjectSession session)
    {
        _session = session;
    }

    /// <summary>Outlines a file (relative to the project root or absolute).</summary>
    public async Task<string> OutlineAsync(Solution solution, string file, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(file))
        {
            return "Give the file to outline, relative to the project root or absolute.";
        }

        ImmutableArray<Document> documents = _session.FindDocuments(solution, file);
        string full = _session.ToAbsolutePath(file);
        string relative = _session.ToRelativePath(full);
        if (documents.IsEmpty)
        {
            return File.Exists(full)
                ? _session.DescribeFileNotLoaded(full) ?? $"{relative} is not part of any loaded project."
                : _session.DescribeMissingFile(file);
        }

        Document document = documents[0];
        if (await document.GetSyntaxRootAsync(cancellationToken).ConfigureAwait(false) is not CompilationUnitSyntax root
            || await document.GetSemanticModelAsync(cancellationToken).ConfigureAwait(false) is not { } model)
        {
            return $"{relative} has no syntax tree.";
        }

        List<Entry> entries = [];
        CollectMembers(root.Members, 0, model, entries, cancellationToken);
        int types = entries.Count(e => e.IsType);
        List<string> projectNames = [.. documents.Select(d => d.Project.Name).Distinct(StringComparer.Ordinal)];
        string projects = (projectNames.Count > 1 ? "projects " : "project ") + string.Join(", ", projectNames);
        TextReport report = new(_session);
        report.Line($"{relative}: {NavigationFormat.Plural(types, "type")}, {NavigationFormat.Plural(entries.Count(e => !e.IsType && !e.IsNamespace), "member")} ({projects})");
        if (entries.Count == 0)
        {
            report.Line("No declarations.");
            return report.ToString();
        }

        int width = entries.Max(e => e.Line).ToString(CultureInfo.InvariantCulture).Length;
        foreach (Entry entry in entries)
        {
            string line = entry.Line.ToString(CultureInfo.InvariantCulture).PadLeft(width);
            report.Line($"{line}  {new string(' ', entry.Depth * 2)}{entry.Text}{(entry.Notes.Count > 0 ? "  [" + string.Join(", ", entry.Notes) + "]" : string.Empty)}");
        }

        return report.ToString();
    }

    private void CollectMembers(SyntaxList<MemberDeclarationSyntax> members, int depth, SemanticModel model, List<Entry> entries, CancellationToken cancellationToken)
    {
        foreach (MemberDeclarationSyntax member in members)
        {
            cancellationToken.ThrowIfCancellationRequested();
            switch (member)
            {
                case BaseNamespaceDeclarationSyntax ns:
                    entries.Add(new Entry(LineOf(ns.Name), depth, "namespace " + ns.Name, [], IsType: false, IsNamespace: true));
                    CollectMembers(ns.Members, depth + 1, model, entries, cancellationToken);
                    break;
                case BaseTypeDeclarationSyntax or DelegateDeclarationSyntax:
                    AddType(member, depth, model, entries, cancellationToken);
                    break;
                case BaseFieldDeclarationSyntax field:
                    foreach (VariableDeclaratorSyntax variable in field.Declaration.Variables)
                    {
                        AddMember(variable, variable.Identifier, depth, model, entries, cancellationToken);
                    }

                    break;
                case GlobalStatementSyntax:
                    break;
                default:
                    AddMember(member, IdentifierOf(member), depth, model, entries, cancellationToken);
                    break;
            }
        }
    }

    private void AddType(MemberDeclarationSyntax declaration, int depth, SemanticModel model, List<Entry> entries, CancellationToken cancellationToken)
    {
        if (model.GetDeclaredSymbol(declaration, cancellationToken) is not INamedTypeSymbol type)
        {
            return;
        }

        string text = type.ToDisplayString(NavigationSymbols.MemberFormat);
        if (type.TypeKind != TypeKind.Delegate && NavigationSymbols.GetBaseList(type) is { Length: > 0 } bases)
        {
            text += " : " + bases;
        }

        if (declaration is EnumDeclarationSyntax enumDeclaration)
        {
            IEnumerable<string> names = enumDeclaration.Members.Take(MaxEnumMembersInline).Select(m => m.Identifier.ValueText);
            text += " { " + string.Join(", ", names) + (enumDeclaration.Members.Count > MaxEnumMembersInline ? $", +{enumDeclaration.Members.Count - MaxEnumMembersInline}" : string.Empty) + " }";
        }

        string modifiers = NavigationSymbols.GetModifiers(type);
        List<string> notes = [];
        if (UnityFacts.GetTypeRole(type) is { } role)
        {
            notes.Add(role);
        }

        int otherParts = type.Locations.Count(l => l.IsInSource && l.SourceTree != declaration.SyntaxTree);
        if (otherParts > 0)
        {
            notes.Add($"partial, {NavigationFormat.Plural(otherParts, "more part")} in other files");
        }

        SyntaxToken identifier = declaration switch
        {
            BaseTypeDeclarationSyntax typeDeclaration => typeDeclaration.Identifier,
            DelegateDeclarationSyntax delegateDeclaration => delegateDeclaration.Identifier,
            _ => declaration.GetFirstToken(),
        };
        entries.Add(new Entry(LineOf(identifier), depth, (modifiers.Length > 0 ? modifiers + " " : string.Empty) + text, notes, IsType: true, IsNamespace: false));
        if (declaration is TypeDeclarationSyntax typed)
        {
            CollectMembers(typed.Members, depth + 1, model, entries, cancellationToken);
        }
    }

    private static void AddMember(SyntaxNode declaration, SyntaxToken identifier, int depth, SemanticModel model, List<Entry> entries, CancellationToken cancellationToken)
    {
        if (model.GetDeclaredSymbol(declaration, cancellationToken) is not { } symbol)
        {
            return;
        }

        List<string> notes = [];
        if (UnityFacts.GetMemberNote(symbol) is { } note)
        {
            notes.Add(note);
        }

        string kind = SymbolFormat.GetKind(symbol);
        string signature = symbol.ToDisplayString(NavigationSymbols.MemberFormat);
        bool kindIsWritten = symbol is IFieldSymbol { IsConst: true } || (symbol is IEventSymbol && signature.StartsWith("event ", StringComparison.Ordinal));
        string text = kindIsWritten ? signature : $"{kind} {signature}";
        string modifiers = NavigationSymbols.GetModifiers(symbol);
        if (modifiers.Length > 0 && symbol.ContainingType?.TypeKind != TypeKind.Interface)
        {
            text = modifiers + " " + text;
        }

        entries.Add(new Entry(LineOf(identifier), depth, text, notes, IsType: false, IsNamespace: false));
    }

    private static SyntaxToken IdentifierOf(MemberDeclarationSyntax member) => member switch
    {
        MethodDeclarationSyntax method => method.Identifier,
        ConstructorDeclarationSyntax constructor => constructor.Identifier,
        DestructorDeclarationSyntax destructor => destructor.Identifier,
        PropertyDeclarationSyntax property => property.Identifier,
        EventDeclarationSyntax @event => @event.Identifier,
        IndexerDeclarationSyntax indexer => indexer.ThisKeyword,
        OperatorDeclarationSyntax @operator => @operator.OperatorToken,
        ConversionOperatorDeclarationSyntax conversion => conversion.Type.GetFirstToken(),
        _ => member.GetFirstToken(),
    };

    private static int LineOf(SyntaxNodeOrToken node) => node.GetLocation()!.GetLineSpan().StartLinePosition.Line + 1;

    private sealed record Entry(int Line, int Depth, string Text, List<string> Notes, bool IsType, bool IsNamespace);
}
