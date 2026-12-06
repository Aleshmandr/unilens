using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Unilens.Output;
using Unilens.Symbols;
using Unilens.Unity;
using Unilens.Workspace;

namespace Unilens.Features.Navigation;

/// <summary>
/// <c>symbol_info</c>: what a symbol is (signature, modifiers, container, declarations, documentation, attributes),
/// its type hierarchy and member counts for a type, and what Unity makes of it: component or asset type, script GUID,
/// serialized fields and their serialized names, Unity messages.
/// </summary>
public sealed class SymbolInfoReport
{
    private const int MaxDeclarations = 10;
    private const int MaxSerializedFields = 40;

    private readonly ProjectSession _session;
    private readonly SymbolResolver _resolver;
    private readonly PackageSourceLocator _packages;

    public SymbolInfoReport(ProjectSession session, SymbolResolver resolver, PackageSourceLocator packages)
    {
        _session = session;
        _resolver = resolver;
        _packages = packages;
    }

    /// <summary>Resolves the query and describes the symbol.</summary>
    public async Task<string> DescribeAsync(Solution solution, SymbolQuery query, CancellationToken cancellationToken)
    {
        (SymbolResolution.Found? found, string? failure) = await NavigationSymbols.ResolveAsync(_resolver, solution, query, cancellationToken).ConfigureAwait(false);
        if (found is null)
        {
            return failure!;
        }

        ISymbol symbol = found.Symbol;
        TextReport report = new(_session);
        report.Line(NavigationSymbols.Describe(symbol));
        if (symbol is not INamespaceSymbol)
        {
            report.Line("Signature: " + GetDeclaration(symbol));
        }

        report.Line("Id: " + SymbolFormat.GetDocumentationId(symbol));
        await AppendContainerAsync(report, symbol, found.Project, solution, cancellationToken).ConfigureAwait(false);
        AppendDocumentation(report, symbol, cancellationToken);
        AppendAttributes(report, symbol);
        switch (symbol)
        {
            case INamedTypeSymbol type:
                AppendType(report, type, solution);
                break;
            case IMethodSymbol or IPropertySymbol or IEventSymbol or IFieldSymbol:
                AppendMember(report, symbol);
                break;
        }

        return report.ToString();
    }

    /// <summary>Modifiers, kind keyword and signature: <c>public class Player : MonoBehaviour, IDamageable</c>.</summary>
    private static string GetDeclaration(ISymbol symbol)
    {
        string modifiers = NavigationSymbols.GetModifiers(symbol);
        string signature = symbol.ToDisplayString(NavigationSymbols.MemberFormat);
        if (symbol is INamedTypeSymbol type && NavigationSymbols.GetBaseList(type) is { Length: > 0 } bases && type.TypeKind != TypeKind.Delegate)
        {
            signature += " : " + bases;
        }

        if (symbol is IEventSymbol && !signature.StartsWith("event ", StringComparison.Ordinal))
        {
            signature = "event " + signature;
        }

        return modifiers.Length > 0 ? modifiers + " " + signature : signature;
    }

    private async Task AppendContainerAsync(TextReport report, ISymbol symbol, Project project, Solution solution, CancellationToken cancellationToken)
    {
        string container = symbol.ContainingType is { } type
            ? $"{SymbolFormat.GetKind(type)} {SymbolFormat.GetQualifiedName(type)}"
            : symbol.ContainingNamespace is { IsGlobalNamespace: false } ns ? "namespace " + ns.ToDisplayString() : "global namespace";
        if (symbol is INamespaceSymbol)
        {
            report.Line($"Declared in {NavigationFormat.Plural(symbol.Locations.Count(l => l.IsInSource), "place")} of source");
            return;
        }

        if (NavigationSymbols.IsInSource(symbol))
        {
            report.Line($"In: {container}; project {project.Name}");
            List<SourcePlace> places = SourcePlace.OfDeclarations(symbol, solution, _session);
            if (places.Count == 1)
            {
                report.Line("Declared at: " + Describe(places[0]));
            }
            else
            {
                report.Line($"Declared in {places.Count} parts:");
                report.List(places, MaxDeclarations, (r, p) => r.Line("  " + Describe(p)));
            }

            return;
        }

        IAssemblySymbol? assembly = symbol.ContainingAssembly;
        string? file = assembly is null ? null : await _packages.GetAssemblyFileAsync(project, assembly, cancellationToken).ConfigureAwait(false);
        report.Line($"In: {container}; assembly {assembly?.Name}{(file is null ? string.Empty : $" ({file})")}");
        if (assembly is not null && _packages.FindPackage(assembly) is { } package)
        {
            IReadOnlyList<SourcePlace> sources = await _packages.FindAsync(symbol, cancellationToken).ConfigureAwait(false);
            report.Line($"Package project {package.Name}" + (sources.Count > 0 ? "; source (not loaded): " + string.Join(", ", sources.Take(3).Select(s => s.Position)) : "; no source file found"));
        }
    }

    private static string Describe(SourcePlace place) => place.Position + (place.IsGenerated ? " [generated]" : string.Empty);

    private static void AppendDocumentation(TextReport report, ISymbol symbol, CancellationToken cancellationToken)
    {
        if (DocumentationText.From(symbol, cancellationToken) is not { } documentation)
        {
            return;
        }

        if (documentation.Summary is not null)
        {
            report.Line("Summary: " + documentation.Summary);
        }

        foreach ((string name, string text) in documentation.Parameters)
        {
            report.Line($"  {name}: {text}");
        }

        if (documentation.Returns is not null)
        {
            report.Line("Returns: " + documentation.Returns);
        }
    }

    private static void AppendAttributes(TextReport report, ISymbol symbol)
    {
        List<string> attributes = [.. symbol.GetAttributes().Select(FormatAttribute)];
        if (symbol is IPropertySymbol property && property.ContainingType?.GetMembers().OfType<IFieldSymbol>()
                .FirstOrDefault(f => SymbolEqualityComparer.Default.Equals(f.AssociatedSymbol, property)) is { } backingField)
        {
            attributes.AddRange(backingField.GetAttributes().Select(a => "field: " + FormatAttribute(a)));
        }

        if (attributes.Count > 0)
        {
            report.Line("Attributes: " + string.Join(" ", attributes.Select(a => $"[{a}]")));
        }
    }

    private static string FormatAttribute(AttributeData attribute)
    {
        if (attribute.ApplicationSyntaxReference?.GetSyntax() is AttributeSyntax syntax)
        {
            return TextReport.TrimLineText(syntax.ToString());
        }

        string name = attribute.AttributeClass?.Name ?? "?";
        if (name.EndsWith("Attribute", StringComparison.Ordinal) && name.Length > "Attribute".Length)
        {
            name = name[..^"Attribute".Length];
        }

        IEnumerable<string> arguments = attribute.ConstructorArguments.Select(a => a.ToCSharpString())
            .Concat(attribute.NamedArguments.Select(a => $"{a.Key} = {a.Value.ToCSharpString()}"));
        string list = string.Join(", ", arguments);
        return list.Length > 0 ? $"{name}({list})" : name;
    }

    private void AppendType(TextReport report, INamedTypeSymbol type, Solution solution)
    {
        List<string> chain = [];
        for (INamedTypeSymbol? current = type.BaseType; current is { SpecialType: SpecialType.None }; current = current.BaseType)
        {
            chain.Add(SymbolFormat.GetQualifiedName(current));
        }

        if (chain.Count > 0)
        {
            report.Line("Base types: " + string.Join(" → ", chain));
        }

        if (!type.AllInterfaces.IsEmpty)
        {
            report.Line("Interfaces: " + string.Join(", ", type.AllInterfaces.Select(SymbolFormat.GetQualifiedName)));
        }

        List<string> counts = [.. type.GetMembers()
            .Where(m => !m.IsImplicitlyDeclared && m is not IMethodSymbol { AssociatedSymbol: not null })
            .GroupBy(m => m is INamedTypeSymbol ? "nested type" : SymbolFormat.GetKind(m))
            .OrderByDescending(g => g.Count())
            .Select(g => g.Count() == 1 ? $"1 {g.Key}" : $"{g.Count()} {PluralNoun(g.Key)}")];
        if (counts.Count > 0)
        {
            report.Line("Members: " + string.Join(", ", counts));
        }

        AppendUnityType(report, type, solution);
    }

    private void AppendUnityType(TextReport report, INamedTypeSymbol type, Solution solution)
    {
        if (UnityFacts.GetTypeRole(type) is not { } role)
        {
            return;
        }

        List<string> facts = [role];
        if (UnitySymbols.IsUnityObject(type) && NavigationSymbols.IsInSource(type) && type.ContainingType is null && type.Arity == 0)
        {
            facts.Add(DescribeScriptAsset(type, solution));
        }

        report.Line("Unity: " + string.Join("; ", facts));
        if (role is "MonoBehaviour" or "ScriptableObject" or "StateMachineBehaviour" or "serializable" && NavigationSymbols.IsInSource(type))
        {
            List<IFieldSymbol> fields = [.. UnityFacts.GetSerializedFields(type)];
            report.Line($"Serialized fields ({fields.Count})" + (fields.Count == 0 ? string.Empty : ": " + string.Join("; ", fields.Take(MaxSerializedFields).Select(f => DescribeField(f, type)))
                + (fields.Count > MaxSerializedFields ? "; " + TextReport.MoreLine(fields.Count - MaxSerializedFields) : string.Empty)));
        }

        List<string> messages = [.. type.GetMembers().OfType<IMethodSymbol>().Where(UnitySymbols.IsUnityMessage).Select(m => m.Name).Distinct(StringComparer.Ordinal)];
        if (messages.Count > 0)
        {
            report.Line("Unity messages: " + string.Join(", ", messages));
        }
    }

    /// <summary>
    /// The script asset of a Unity object type: Unity links a <c>MonoBehaviour</c> or <c>ScriptableObject</c> to the
    /// <c>.cs</c> file named after it, and assets refer to it by the GUID in the file's <c>.meta</c>.
    /// </summary>
    private string DescribeScriptAsset(INamedTypeSymbol type, Solution solution)
    {
        foreach (Location location in type.Locations.Where(l => l.IsInSource))
        {
            string? path = location.SourceTree?.FilePath;
            if (path is null || solution.GetDocument(location.SourceTree!) is null
                || !string.Equals(Path.GetFileNameWithoutExtension(path), type.Name, StringComparison.Ordinal))
            {
                continue;
            }

            string relative = _session.ToRelativePath(path);
            return UnityMetaFiles.GetScriptGuid(path) is { } guid
                ? $"script GUID {guid} ({relative}.meta)"
                : $"script {relative} has no .meta file yet (Unity writes it on import)";
        }

        return "no file is named after the class, so Unity cannot attach or create it as a script";
    }

    private static string DescribeField(IFieldSymbol field, INamedTypeSymbol type)
    {
        string name = UnitySymbols.GetSerializedName(field) ?? field.Name;
        string text = $"{name}: {field.Type.ToDisplayString(NavigationSymbols.TypeNameFormat)}";
        if (UnitySymbols.HasAttribute(field, "UnityEngine.SerializeReference"))
        {
            text += " [SerializeReference]";
        }

        if (!SymbolEqualityComparer.Default.Equals(field.ContainingType, type))
        {
            text += $" (from {field.ContainingType.Name})";
        }

        return text;
    }

    private static void AppendMember(TextReport report, ISymbol member)
    {
        if (NavigationSymbols.GetOverridden(member) is { } overridden)
        {
            report.Line("Overrides: " + NavigationSymbols.Display(overridden.OriginalDefinition));
        }

        List<string> implemented = [.. NavigationSymbols.GetImplementedInterfaceMembers(member).Select(m => NavigationSymbols.Display(m.OriginalDefinition))];
        if (implemented.Count > 0)
        {
            report.Line("Implements: " + string.Join(", ", implemented));
        }

        if (member is IMethodSymbol method)
        {
            if (UnitySymbols.IsUnityMessage(method))
            {
                report.Line("Unity: a message Unity calls by name");
            }

            return;
        }

        if (member.ContainingType is not { } type || !UnitySymbols.IsSerializableType(type) || member is IEventSymbol)
        {
            return;
        }

        if (UnitySymbols.GetSerializedName(member) is { } serializedName)
        {
            bool byReference = UnityFacts.GetMemberNote(member)?.EndsWith("SerializeReference", StringComparison.Ordinal) == true;
            report.Line($"Unity: serialized{(byReference ? " by reference ([SerializeReference])" : string.Empty)}; key '{serializedName}' in scenes, prefabs and assets");
        }
        else if (member is IFieldSymbol)
        {
            report.Line("Unity: not serialized");
        }
    }

    private static string PluralNoun(string noun) => noun switch
    {
        "property" => "properties",
        "nested type" => "nested types",
        "enum member" => "enum members",
        "local function" => "local functions",
        _ => noun + "s",
    };
}
