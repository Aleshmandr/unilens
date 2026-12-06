using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Rename;
using Microsoft.CodeAnalysis.Text;
using Unilens.Assets;
using Unilens.Output;
using Unilens.Symbols;
using Unilens.Unity;
using Unilens.Workspace;

namespace Unilens.Features.Refactoring;

/// <summary>Options of <see cref="RenameService.RenameAsync"/>.</summary>
/// <param name="RenameOverloads">Also rename the other overloads of a method.</param>
/// <param name="RenameInStrings">Also rename the name inside string literals.</param>
/// <param name="RenameInComments">Also rename the name inside comments.</param>
/// <param name="Preview">Describe the change without writing it.</param>
public sealed record RenameOptions(bool RenameOverloads = false, bool RenameInStrings = false, bool RenameInComments = false, bool Preview = false);

/// <summary>
/// Renames a symbol with Roslyn's renamer and Unity's rules: a script file is renamed with its <c>.meta</c>, a
/// serialized field keeps its data with <c>[FormerlySerializedAs]</c>, a <c>[SerializeReference]</c> type keeps it with
/// <c>[MovedFrom]</c>, and names Unity uses from assets or as messages are reported. Refuses a rename that would break
/// the code or change what other code refers to.
/// </summary>
public sealed class RenameService
{
    private const int ProblemLimit = 20;
    private const string FormerlySerializedAsName = "UnityEngine.Serialization.FormerlySerializedAsAttribute";
    private const string MovedFromName = "UnityEngine.Scripting.APIUpdating.MovedFromAttribute";

    private readonly ProjectSession _session;
    private readonly SymbolResolver _resolver;
    private readonly UnityAssetLookup _assets;

    public RenameService(ProjectSession session, SymbolResolver resolver, UnityAssetLookup assets)
    {
        _session = session;
        _resolver = resolver;
        _assets = assets;
    }

    /// <summary>Renames the symbol <paramref name="query"/> addresses to <paramref name="newName"/> and returns the report.</summary>
    public async Task<string> RenameAsync(Solution solution, SymbolQuery query, string newName, RenameOptions options, CancellationToken cancellationToken)
    {
        SymbolResolution resolution = await _resolver.ResolveAsync(solution, query, cancellationToken).ConfigureAwait(false);
        if (resolution is not SymbolResolution.Found found)
        {
            return _resolver.FormatFailure(resolution);
        }

        newName = newName.Trim();
        ISymbol symbol = NormalizeForRename(found.Symbol);
        string? refusal = CheckRenamable(symbol, solution) ?? ValidateName(symbol, newName);
        if (refusal is not null)
        {
            return refusal;
        }

        string identifier = newName.TrimStart('@');
        RefactoringPlan plan = new($"rename {RefactoringTargets.Describe(symbol)} to {identifier}");
        Solution renamed;
        try
        {
            SymbolRenameOptions renameOptions = new(options.RenameOverloads, options.RenameInStrings, options.RenameInComments, RenameFile: symbol is INamedTypeSymbol);
            renamed = await Renamer.RenameSymbolAsync(solution, symbol, renameOptions, newName, cancellationToken).ConfigureAwait(false);
        }
        catch (ArgumentException exception)
        {
            return $"Cannot {plan.Title}: {exception.Message}";
        }

        refusal = FindReadOnlyChange(solution, renamed, plan.Title);
        if (refusal is not null)
        {
            return refusal;
        }

        (renamed, refusal) = RenameFiles(solution, renamed, symbol, identifier, plan);
        if (refusal is not null)
        {
            return refusal;
        }

        ProjectId projectId = solution.GetDocumentId(symbol.Locations.First(l => l.IsInSource).SourceTree)!.ProjectId;
        Solution renamedOnly = renamed;
        renamed = await AddUnityAttributesAsync(solution, renamed, symbol, projectId, identifier, plan, cancellationToken).ConfigureAwait(false);
        refusal = await CheckConflictsAsync(solution, renamedOnly, renamed, projectId, identifier, plan.Title, cancellationToken).ConfigureAwait(false);
        if (refusal is not null)
        {
            return refusal;
        }

        await AddWarningsAsync(solution, symbol, projectId, identifier, options, plan, cancellationToken).ConfigureAwait(false);
        return await RefactoringCommit.RunAsync(_session, solution, renamed, plan, options.Preview, cancellationToken).ConfigureAwait(false);
    }

    private static ISymbol NormalizeForRename(ISymbol symbol)
    {
        symbol = RefactoringTargets.Normalize(symbol);
        return symbol is IMethodSymbol { MethodKind: MethodKind.Constructor or MethodKind.StaticConstructor or MethodKind.Destructor } method
            ? method.ContainingType
            : symbol;
    }

    private string? CheckRenamable(ISymbol symbol, Solution solution)
    {
        if (symbol is INamespaceSymbol)
        {
            return $"Cannot rename namespace {symbol.ToDisplayString()}: renaming a namespace changes every file that declares it and " +
                "the type names Unity stores for [SerializeReference] data. Edit the namespace declarations instead.";
        }

        if (symbol is IMethodSymbol { MethodKind: MethodKind.UserDefinedOperator or MethodKind.Conversion })
        {
            return $"Cannot rename {RefactoringTargets.Describe(symbol)}: operators have fixed names.";
        }

        if (RefactoringTargets.CheckEditable(symbol, solution, _session, "rename") is { } refusal)
        {
            return refusal;
        }

        foreach (ISymbol baseMember in RefactoringTargets.GetOverriddenAndImplemented(symbol))
        {
            if (!baseMember.Locations.Any(l => l.IsInSource))
            {
                return $"Cannot rename {RefactoringTargets.Describe(symbol)}: it overrides or implements {RefactoringTargets.Describe(baseMember)} " +
                    $"from {baseMember.ContainingAssembly?.Name ?? "an assembly"}, whose name is fixed.";
            }
        }

        return null;
    }

    private static string? ValidateName(ISymbol symbol, string newName)
    {
        string identifier = newName.StartsWith('@') ? newName[1..] : newName;
        if (!SyntaxFacts.IsValidIdentifier(identifier))
        {
            return $"'{newName}' is not a valid C# identifier.";
        }

        if (!newName.StartsWith('@') && SyntaxFacts.GetKeywordKind(identifier) != SyntaxKind.None)
        {
            return $"'{identifier}' is a C# keyword; pass '@{identifier}' to use it as a name.";
        }

        return identifier == symbol.Name ? $"{RefactoringTargets.Describe(symbol)} is already named {identifier}." : null;
    }

    private string? FindReadOnlyChange(Solution solution, Solution renamed, string title)
    {
        foreach (DocumentId id in NewErrorCheck.ChangedDocuments(solution, renamed))
        {
            if (solution.GetDocument(id)?.FilePath is { } path && RefactoringTargets.IsReadOnly(solution, _session, path))
            {
                return $"Cannot {title}: it would change {_session.ToRelativePath(path)}, which is in a read-only package.";
            }
        }

        return null;
    }

    /// <summary>
    /// Turns Roslyn's document renames (it changes only the document name) into file renames, which the session performs
    /// together with the <c>.meta</c>. Warns when a script's file name no longer matches its <c>MonoBehaviour</c> or
    /// <c>ScriptableObject</c>.
    /// </summary>
    private (Solution Solution, string? Refusal) RenameFiles(Solution solution, Solution renamed, ISymbol symbol, string identifier, RefactoringPlan plan)
    {
        bool unityScript = symbol is INamedTypeSymbol type && (UnitySymbols.IsMonoBehaviour(type) || UnitySymbols.IsScriptableObject(type));
        foreach (ProjectChanges projectChanges in renamed.GetChanges(solution).GetProjectChanges())
        {
            foreach (DocumentId id in projectChanges.GetChangedDocuments())
            {
                Document oldDocument = projectChanges.OldProject.GetDocument(id)!;
                Document newDocument = projectChanges.NewProject.GetDocument(id)!;
                if (oldDocument.FilePath is not { } oldPath || oldDocument.Name == newDocument.Name)
                {
                    continue;
                }

                // Roslyn renames any file that holds a single type; Unity's rule is only for a file named after the type.
                if (symbol is not INamedTypeSymbol || !string.Equals(Path.GetFileNameWithoutExtension(oldPath), symbol.Name, StringComparison.Ordinal))
                {
                    renamed = renamed.WithDocumentName(id, oldDocument.Name);
                    continue;
                }

                string expected = identifier + Path.GetExtension(oldPath);
                string target = Path.Combine(Path.GetDirectoryName(oldPath)!, expected);
                bool taken = File.Exists(target) && !PathComparer.Instance.Equals(target, oldPath);
                if (newDocument.Name != expected || taken)
                {
                    if (unityScript)
                    {
                        return (renamed, $"Cannot {plan.Title}: {_session.ToRelativePath(target)} already exists, and Unity needs the script file " +
                            "named after the class. Move or rename that file first.");
                    }

                    plan.Warnings.Add($"{_session.ToRelativePath(oldPath)} keeps its name: {_session.ToRelativePath(target)} already exists.");
                    renamed = renamed.WithDocumentName(id, oldDocument.Name);
                    continue;
                }

                renamed = renamed.WithDocumentFilePath(id, target);
            }
        }

        if (unityScript)
        {
            string[] paths = [.. symbol.Locations.Where(l => l.IsInSource).Select(l => renamed.GetDocument(solution.GetDocumentId(l.SourceTree)!)?.FilePath ?? l.SourceTree!.FilePath)];
            if (!paths.Any(p => string.Equals(Path.GetFileNameWithoutExtension(p), identifier, StringComparison.Ordinal)))
            {
                plan.Warnings.Add($"Unity needs the file of a {(UnitySymbols.IsMonoBehaviour((INamedTypeSymbol)symbol) ? "MonoBehaviour" : "ScriptableObject")} " +
                    $"named after the class: {string.Join(", ", paths.Select(_session.ToRelativePath))} will not match {identifier}. " +
                    "Rename the file in Unity or with its .meta, or Unity cannot load the script.");
            }
        }

        return (renamed, null);
    }

    private async Task<Solution> AddUnityAttributesAsync(
        Solution solution,
        Solution renamed,
        ISymbol symbol,
        ProjectId projectId,
        string identifier,
        RefactoringPlan plan,
        CancellationToken cancellationToken)
    {
        if (symbol is IFieldSymbol or IPropertySymbol && UnitySymbols.GetSerializedName(symbol) is { } serializedName)
        {
            renamed = await AddFormerlySerializedAsAsync(renamed, symbol, projectId, identifier, serializedName, plan, cancellationToken).ConfigureAwait(false);
            await ListSerializedDataAsync(solution, symbol, serializedName, plan, cancellationToken).ConfigureAwait(false);
        }
        else if (symbol is INamedTypeSymbol type)
        {
            // Unity stores a nested class as Outer/Inner, so renaming any type changes the stored names of its nested types too.
            foreach (INamedTypeSymbol stored in GetTypesWithStoredNames(type))
            {
                renamed = await KeepSerializeReferenceDataAsync(renamed, stored, type, projectId, identifier, plan, cancellationToken).ConfigureAwait(false);
            }
        }

        return renamed;
    }

    /// <summary>The type and its nested types, at any depth, that Unity may store by <c>[SerializeReference]</c>.</summary>
    private static IEnumerable<INamedTypeSymbol> GetTypesWithStoredNames(INamedTypeSymbol type)
    {
        if (UnityAssetLookup.CanBeSerializeReference(type) && UnitySymbols.IsSerializableType(type))
        {
            yield return type;
        }

        foreach (INamedTypeSymbol nested in type.GetTypeMembers())
        {
            foreach (INamedTypeSymbol stored in GetTypesWithStoredNames(nested))
            {
                yield return stored;
            }
        }
    }

    private async Task<Solution> AddFormerlySerializedAsAsync(
        Solution renamed,
        ISymbol symbol,
        ProjectId projectId,
        string identifier,
        string serializedName,
        RefactoringPlan plan,
        CancellationToken cancellationToken)
    {
        IFieldSymbol? field = symbol as IFieldSymbol ?? UnitySymbols.GetSerializedBackingField((IPropertySymbol)symbol);
        bool isProperty = symbol is IPropertySymbol;
        string attribute = isProperty ? $"[field: FormerlySerializedAs(\"{serializedName}\")]" : $"[FormerlySerializedAs(\"{serializedName}\")]";
        if (field is not null && HasFormerName(field, serializedName))
        {
            plan.Notes.Add($"Unity keeps the serialized data: the declaration already has {attribute}.");
            return renamed;
        }

        Compilation? compilation = await renamed.GetProject(projectId)!.GetCompilationAsync(cancellationToken).ConfigureAwait(false);
        if (compilation?.GetTypeByMetadataName(FormerlySerializedAsName) is null)
        {
            plan.Warnings.Add($"{FormerlySerializedAsName} is not referenced, so {attribute} was not added; without it Unity loses the field's serialized data.");
            return renamed;
        }

        if (await FindDeclarationAsync(renamed, compilation, GetRenamedDocumentationId(symbol, identifier), cancellationToken).ConfigureAwait(false) is not { } declaration)
        {
            plan.Warnings.Add($"Could not find the renamed declaration to add {attribute}; add it by hand or Unity loses the field's serialized data.");
            return renamed;
        }

        (Document document, MemberDeclarationSyntax member) = declaration;
        if (member is FieldDeclarationSyntax fieldDeclaration && fieldDeclaration.Declaration.Variables.Count > 1)
        {
            (document, member) = await IsolateDeclaratorAsync(document, fieldDeclaration, identifier, cancellationToken).ConfigureAwait(false);
        }

        SourceText text = await document.GetTextAsync(cancellationToken).ConfigureAwait(false);
        List<TextChange> changes = [SourceEdits.InsertAttributeList(text, member, attribute)];
        SemanticModel? model = await document.GetSemanticModelAsync(cancellationToken).ConfigureAwait(false);
        bool imported = model?.LookupNamespacesAndTypes(member.SpanStart, name: "FormerlySerializedAsAttribute")
            .Any(s => s.ContainingNamespace?.ToDisplayString() == "UnityEngine.Serialization") == true;
        string usingNote = string.Empty;
        if (!imported && await document.GetSyntaxRootAsync(cancellationToken).ConfigureAwait(false) is CompilationUnitSyntax root)
        {
            bool systemFirst = SourceEdits.SortSystemFirst(_session.GetEditorConfigOptions(document.FilePath!));
            if (SourceEdits.AddUsing(text, root, member.SpanStart, "UnityEngine.Serialization", systemFirst) is { } addUsing)
            {
                changes.Add(addUsing);
                usingNote = " and using UnityEngine.Serialization";
            }
        }

        SourceText newText = text.WithChanges(changes.OrderBy(c => c.Span.Start));
        plan.Notes.Add($"Added {attribute}{usingNote} so Unity keeps the serialized data.");
        return renamed.WithDocumentText(renamed.GetDocumentIdsWithFilePath(document.FilePath), newText, PreservationMode.PreserveIdentity);
    }

    private static bool HasFormerName(IFieldSymbol field, string serializedName) =>
        field.GetAttributes().Any(a => a.AttributeClass?.ToDisplayString() == FormerlySerializedAsName
            && a.ConstructorArguments.Length > 0
            && a.ConstructorArguments[0].Value as string == serializedName);

    /// <summary>The documentation id <paramref name="symbol"/> has once renamed to <paramref name="identifier"/>.</summary>
    private static string? GetRenamedDocumentationId(ISymbol symbol, string identifier)
    {
        if (symbol.GetDocumentationCommentId() is not { } oldId)
        {
            return null;
        }

        string newSimpleName = symbol is INamedTypeSymbol { Arity: > 0 } generic ? $"{identifier}`{generic.Arity}" : identifier;
        int dot = oldId.LastIndexOf('.');
        return (dot > 1 ? oldId[..(dot + 1)] : oldId[..2]) + newSimpleName;
    }

    /// <summary>The declaration of a field, property or type in the renamed solution, found by its new documentation id.</summary>
    private static async Task<(Document Document, MemberDeclarationSyntax Member)?> FindDeclarationAsync(
        Solution renamed,
        Compilation compilation,
        string? newId,
        CancellationToken cancellationToken)
    {
        if (newId is null || DocumentationCommentId.GetFirstSymbolForDeclarationId(newId, compilation) is not { } renamedSymbol)
        {
            return null;
        }

        foreach (SyntaxReference reference in renamedSymbol.DeclaringSyntaxReferences)
        {
            SyntaxNode node = await reference.GetSyntaxAsync(cancellationToken).ConfigureAwait(false);
            MemberDeclarationSyntax? member = node switch
            {
                VariableDeclaratorSyntax { Parent.Parent: FieldDeclarationSyntax field } => field,
                MemberDeclarationSyntax declaration => declaration,
                _ => null,
            };
            if (member is not null && renamed.GetDocument(reference.SyntaxTree) is { } document)
            {
                return (document, member);
            }
        }

        return null;
    }

    /// <summary>Moves one variable of <c>int a, b;</c> into a declaration of its own, so an attribute applies to it alone.</summary>
    private static async Task<(Document Document, MemberDeclarationSyntax Member)> IsolateDeclaratorAsync(
        Document document,
        FieldDeclarationSyntax field,
        string identifier,
        CancellationToken cancellationToken)
    {
        VariableDeclaratorSyntax declarator = field.Declaration.Variables.First(v => v.Identifier.ValueText == identifier);
        SourceText text = await document.GetTextAsync(cancellationToken).ConfigureAwait(false);
        SyntaxAnnotation marker = new();
        FieldDeclarationSyntax rest = field.WithDeclaration(field.Declaration.WithVariables(field.Declaration.Variables.Remove(declarator)));
        FieldDeclarationSyntax single = field
            .WithDeclaration(field.Declaration.WithVariables(SyntaxFactory.SingletonSeparatedList(declarator.WithoutTrivia())))
            .WithLeadingTrivia(SyntaxFactory.Whitespace(SourceEdits.GetIndentation(text, field.SpanStart)))
            .WithTrailingTrivia(field.GetTrailingTrivia())
            .WithAdditionalAnnotations(marker);
        SyntaxNode root = (await document.GetSyntaxRootAsync(cancellationToken).ConfigureAwait(false))!;
        Document changed = document.WithSyntaxRoot(root.ReplaceNode(field, [rest, single]));
        SyntaxNode newRoot = (await changed.GetSyntaxRootAsync(cancellationToken).ConfigureAwait(false))!;
        return (changed, newRoot.GetAnnotatedNodes(marker).OfType<FieldDeclarationSyntax>().Single());
    }

    private async Task ListSerializedDataAsync(Solution solution, ISymbol symbol, string serializedName, RefactoringPlan plan, CancellationToken cancellationToken)
    {
        if (symbol.ContainingType is not { } type || !UnitySymbols.IsUnityObject(type) && !UnitySymbols.IsSerializableType(type))
        {
            return;
        }

        if (!await _assets.IsReadyAsync(cancellationToken).ConfigureAwait(false))
        {
            plan.Notes.Add(_assets.NotCheckedWarning);
            return;
        }

        // A field of a [Serializable] type is stored inside the scripts that hold the type.
        List<string> files = [.. (await _assets.FindFieldDataAsync(solution, type, serializedName, cancellationToken).ConfigureAwait(false) ?? [])
            .Select(usage => $"{usage.File} ({usage.Count}{(usage.InPrefabOverrides ? ", prefab overrides" : string.Empty)})")];

        plan.Notes.Add(files.Count == 0
            ? "No asset stores data of the field."
            : $"Assets with data of the field ({files.Count}; [FormerlySerializedAs] keeps it): {UnityAssetLookup.JoinFiles(files)}");
    }

    /// <summary>
    /// Keeps the <c>[SerializeReference]</c> data of <paramref name="type"/>, whose stored name changes with the rename of
    /// <paramref name="renamedType"/> (the type itself or a type that contains it), with <c>[MovedFrom]</c>.
    /// </summary>
    private async Task<Solution> KeepSerializeReferenceDataAsync(
        Solution renamed,
        INamedTypeSymbol type,
        INamedTypeSymbol renamedType,
        ProjectId projectId,
        string identifier,
        RefactoringPlan plan,
        CancellationToken cancellationToken)
    {
        string className = UnityAssetLookup.GetSerializedClassName(type);
        string attribute = $"[UnityEngine.Scripting.APIUpdating.MovedFrom(true, sourceClassName: \"{className}\")]";
        if (!await _assets.IsReadyAsync(cancellationToken).ConfigureAwait(false))
        {
            plan.Warnings.Add($"{_assets.NotCheckedWarning} If assets store {className} by [SerializeReference], add {attribute} to it or Unity loses that data.");
            return renamed;
        }

        IReadOnlyList<SerializeReferenceUsage> usages = await _assets.Index.FindSerializeReferenceUsagesAsync(
            className, UnityAssetLookup.GetSerializedNamespace(type), type.ContainingAssembly.Name, cancellationToken).ConfigureAwait(false);
        if (usages.Count == 0)
        {
            return renamed;
        }

        plan.Warnings.Add($"Assets store {className} by [SerializeReference] ({usages.Count}): {UnityAssetLookup.JoinFiles(usages.Select(u => u.File))}. " +
            "Unity reads them under the new name through [MovedFrom]; open and save them in Unity to update them.");
        bool present = type.GetAttributes().Any(a => a.AttributeClass?.ToDisplayString() == MovedFromName
            && a.NamedArguments.Concat(a.ConstructorArguments.Select(c => new KeyValuePair<string, TypedConstant>(string.Empty, c)))
                .Any(argument => argument.Value.Value as string == className));
        Compilation? compilation = await renamed.GetProject(projectId)!.GetCompilationAsync(cancellationToken).ConfigureAwait(false);
        if (present || compilation?.GetTypeByMetadataName(MovedFromName) is null)
        {
            if (!present)
            {
                plan.Warnings.Add($"{MovedFromName} is not referenced, so {attribute} was not added.");
            }

            return renamed;
        }

        // The id of a nested type follows that of the renamed type that contains it: T:Arena.Gun.Effect for T:Arena.Weapon.Effect.
        string? oldRenamedId = renamedType.GetDocumentationCommentId();
        string? newId = type.GetDocumentationCommentId() is { } oldId && oldRenamedId is not null && oldId.StartsWith(oldRenamedId, StringComparison.Ordinal)
            ? GetRenamedDocumentationId(renamedType, identifier) + oldId[oldRenamedId.Length..]
            : null;
        if (await FindDeclarationAsync(renamed, compilation, newId, cancellationToken).ConfigureAwait(false) is not { } declaration)
        {
            plan.Warnings.Add($"Could not find the renamed declaration to add {attribute}; add it by hand.");
            return renamed;
        }

        SourceText text = await declaration.Document.GetTextAsync(cancellationToken).ConfigureAwait(false);
        SourceText newText = text.WithChanges(SourceEdits.InsertAttributeList(text, declaration.Member, attribute));
        plan.Notes.Add($"Added {attribute} so Unity keeps the [SerializeReference] data.");
        return renamed.WithDocumentText(renamed.GetDocumentIdsWithFilePath(declaration.Document.FilePath), newText, PreservationMode.PreserveIdentity);
    }

    /// <summary>
    /// New compiler errors in the final solution, and changed bindings in the solution of the plain rename (Unity's
    /// attributes add tokens, which the token-by-token binding check cannot align).
    /// </summary>
    private async Task<string?> CheckConflictsAsync(
        Solution solution,
        Solution renamedOnly,
        Solution renamed,
        ProjectId projectId,
        string identifier,
        string title,
        CancellationToken cancellationToken)
    {
        List<DocumentId> documents = [.. NewErrorCheck.ChangedDocuments(solution, renamed)];
        documents.AddRange(await NewErrorCheck.FindDocumentsMentioningAsync(renamed, projectId, identifier, cancellationToken).ConfigureAwait(false));
        ImmutableArray<Diagnostic> errors = await NewErrorCheck.FindAsync(solution, renamed, documents, cancellationToken).ConfigureAwait(false);
        ImmutableArray<ChangedBinding> bindings = await RenameBindingCheck.FindAsync(solution, renamedOnly, documents, identifier, cancellationToken).ConfigureAwait(false);
        if (errors.IsEmpty && bindings.IsEmpty)
        {
            return null;
        }

        TextReport report = new(_session);
        report.Line($"Not renamed: {title} conflicts with existing code ({RefactoringCommit.Count(errors.Length + bindings.Length, "problem")}). Pick another name or resolve these first:");
        report.List(errors, ProblemLimit, (r, d) => r.Location(d.Location, $"{d.Id}: {d.GetMessage(System.Globalization.CultureInfo.InvariantCulture)}"));
        report.List(bindings, ProblemLimit, (r, b) => r.Location(b.Location, $"would refer to {b.After ?? "nothing"} instead of {b.Before}"));
        return report.ToString();
    }

    private async Task AddWarningsAsync(Solution solution, ISymbol symbol, ProjectId projectId, string identifier, RenameOptions options, RefactoringPlan plan, CancellationToken cancellationToken)
    {
        ImmutableArray<Location> inactive = await InactiveCodeSearch.FindAsync(solution, projectId, symbol, cancellationToken).ConfigureAwait(false);
        if (!inactive.IsEmpty)
        {
            plan.Warnings.Add($"Inactive #if branches (compiled under other defines, such as a platform's) still say {symbol.Name} " +
                $"({RefactoringCommit.Count(inactive.Length, "mention")}); the rename cannot see them, so rename them by hand: " +
                UnityAssetLookup.JoinFiles(inactive.Select(l => SymbolFormat.FormatLocation(l, _session)), 10));
        }

        if (!options.RenameInStrings && symbol is not (ILocalSymbol or IParameterSymbol or ITypeParameterSymbol or IRangeVariableSymbol))
        {
            List<string> names = [symbol.Name];
            if (UnitySymbols.GetSerializedName(symbol) is { } serializedName && serializedName != symbol.Name)
            {
                names.Add(serializedName);
            }

            ImmutableArray<Location> literals = await StringLiteralSearch.FindAsync(solution, projectId, names, cancellationToken).ConfigureAwait(false);
            if (!literals.IsEmpty)
            {
                plan.Warnings.Add($"{RefactoringCommit.Count(literals.Length, "string literal")} still say \"{symbol.Name}\" (FindProperty, Invoke, SendMessage…; " +
                    $"renameInStrings=true renames them): {UnityAssetLookup.JoinFiles(literals.Select(l => SymbolFormat.FormatLocation(l, _session)))}");
            }
        }

        if (symbol is IPropertySymbol property && UnitySymbols.GetUnityEventSetter(property) is { } setter)
        {
            if (!await _assets.IsReadyAsync(cancellationToken).ConfigureAwait(false))
            {
                plan.Warnings.Add($"{_assets.NotCheckedWarning} UnityEvents in scenes and prefabs may call its setter {setter.Name} by name.");
            }
            else if (await _assets.FindPersistentCallFilesAsync(solution, property.ContainingType, setter.Name, cancellationToken).ConfigureAwait(false) is { Length: > 0 } setterCallers)
            {
                plan.Warnings.Add($"UnityEvents in assets call the setter {setter.Name} by name (m_MethodName) and are not changed; reassign them in Unity: {UnityAssetLookup.JoinFiles(setterCallers)}");
            }
        }

        if (symbol is not IMethodSymbol { MethodKind: MethodKind.Ordinary } method || method.ContainingType is not { } type)
        {
            return;
        }

        if (UnitySymbols.IsUnityMessage(method))
        {
            plan.Warnings.Add($"Unity calls {method.Name} on {type.Name} by name as a message; after the rename Unity no longer calls it.");
        }

        if (UnitySymbols.IsMessage(type, identifier, method.IsStatic))
        {
            plan.Warnings.Add($"{identifier} is a Unity message: Unity will call the renamed method on {type.Name} by name.");
        }

        if (UnitySymbols.CanReceiveAnimationEvent(method))
        {
            if (!await _assets.IsReadyAsync(cancellationToken).ConfigureAwait(false))
            {
                plan.Warnings.Add($"{_assets.NotCheckedWarning} AnimationEvents in animation clips may call {method.Name} by name.");
            }
            else if (await _assets.FindAnimationEventFilesAsync(method.Name, cancellationToken).ConfigureAwait(false) is { Length: > 0 } clips)
            {
                plan.Warnings.Add($"AnimationEvents call a function named {method.Name} by name (functionName, matched by name; the clips name no class) " +
                    $"and are not changed; Unity no longer finds the renamed method. Rename the events in Unity: {UnityAssetLookup.JoinFiles(clips)}");
            }
        }

        if (!UnitySymbols.IsUnityObject(type) || method.DeclaredAccessibility != Accessibility.Public)
        {
            return;
        }

        if (!await _assets.IsReadyAsync(cancellationToken).ConfigureAwait(false))
        {
            plan.Warnings.Add($"{_assets.NotCheckedWarning} UnityEvents in scenes and prefabs may call {method.Name} by name.");
            return;
        }

        string[] files = await _assets.FindPersistentCallFilesAsync(solution, type, method.Name, cancellationToken).ConfigureAwait(false);
        if (files.Length > 0)
        {
            plan.Warnings.Add($"UnityEvents in assets call {method.Name} by name (m_MethodName) and are not changed; reassign them in Unity: {UnityAssetLookup.JoinFiles(files)}");
        }
    }
}
