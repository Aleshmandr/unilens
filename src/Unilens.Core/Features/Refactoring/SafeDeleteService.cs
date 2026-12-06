using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.FindSymbols;
using Microsoft.CodeAnalysis.Text;
using Unilens.Assets;
using Unilens.Output;
using Unilens.Symbols;
using Unilens.Unity;
using Unilens.Workspace;

namespace Unilens.Features.Refactoring;

/// <summary>Options of <see cref="SafeDeleteService.DeleteAsync"/>.</summary>
/// <param name="Preview">Describe the deletion without writing it.</param>
/// <param name="Force">Delete even though assets hold data of the symbol, call it by name, or could not be checked.</param>
/// <param name="Limit">How many references to list when the deletion is refused.</param>
public sealed record SafeDeleteOptions(bool Preview = false, bool Force = false, int Limit = 30);

/// <summary>
/// Deletes a type or member only when nothing uses it: no code reference outside its own declaration, and no asset
/// that uses the script, stores data of the field or calls the method by name (the last two can be forced).
/// </summary>
public sealed class SafeDeleteService
{
    private readonly ProjectSession _session;
    private readonly SymbolResolver _resolver;
    private readonly UnityAssetLookup _assets;

    public SafeDeleteService(ProjectSession session, SymbolResolver resolver, UnityAssetLookup assets)
    {
        _session = session;
        _resolver = resolver;
        _assets = assets;
    }

    /// <summary>Deletes the symbol <paramref name="query"/> addresses, or explains why not.</summary>
    public async Task<string> DeleteAsync(Solution solution, SymbolQuery query, SafeDeleteOptions options, CancellationToken cancellationToken)
    {
        SymbolResolution resolution = await _resolver.ResolveAsync(solution, query, cancellationToken).ConfigureAwait(false);
        if (resolution is not SymbolResolution.Found found)
        {
            return _resolver.FormatFailure(resolution);
        }

        ISymbol symbol = RefactoringTargets.Normalize(found.Symbol);
        string what = RefactoringTargets.Describe(symbol);
        string? refusal = CheckDeletable(symbol, solution) ?? await CheckOverridesAsync(symbol, solution, cancellationToken).ConfigureAwait(false);
        if (refusal is not null)
        {
            return refusal;
        }

        ImmutableArray<Location> references = await FindReferencesAsync(symbol, solution, cancellationToken).ConfigureAwait(false);
        if (!references.IsEmpty)
        {
            TextReport report = new(_session);
            int files = references.Select(l => l.SourceTree?.FilePath).Distinct(StringComparer.Ordinal).Count();
            report.Line($"Not deleted: {what} has {RefactoringCommit.Count(references.Length, "reference")} in {RefactoringCommit.Count(files, "file")} " +
                "(uses inside its own declaration do not count). Remove them first:");
            report.List(references, options.Limit, (r, location) => r.Location(location));
            return report.ToString();
        }

        RefactoringPlan plan = new($"delete {what}");
        refusal = await CheckAssetsAsync(solution, symbol, options.Force, plan, cancellationToken).ConfigureAwait(false);
        if (refusal is not null)
        {
            return refusal;
        }

        ProjectId projectId = solution.GetDocumentId(symbol.Locations.First(l => l.IsInSource).SourceTree)!.ProjectId;
        // Inactive code inside the declaration goes with it.
        List<SyntaxReference> own = [.. DeclarationRemover.GetDeclarations(symbol)];
        ImmutableArray<Location> inactive = [.. (await InactiveCodeSearch.FindAsync(solution, projectId, symbol, cancellationToken).ConfigureAwait(false))
            .Where(l => !own.Any(r => PathComparer.Instance.Equals(r.SyntaxTree.FilePath, l.SourceTree?.FilePath) && r.Span.Contains(l.SourceSpan)))];
        if (!inactive.IsEmpty)
        {
            if (!options.Force)
            {
                TextReport report = new(_session);
                report.Line($"Not deleted: {what} has no references the compiler sees, but code in inactive #if branches (compiled under other " +
                    $"defines, such as a platform's) names it {RefactoringCommit.Count(inactive.Length, "time")}. Check them, or pass force=true to delete it anyway:");
                report.List(inactive, options.Limit, (r, location) => r.Location(location));
                return report.ToString();
            }

            plan.Warnings.Add($"Deleted although code in inactive #if branches names it: {UnityAssetLookup.JoinFiles(inactive.Select(l => SymbolFormat.FormatLocation(l, _session)))}");
        }

        await AddStringLiteralWarningAsync(solution, symbol, projectId, plan, cancellationToken).ConfigureAwait(false);
        Solution deleted = await DeclarationRemover.RemoveAsync(solution, symbol, cancellationToken).ConfigureAwait(false);

        List<DocumentId> checkedDocuments = [.. NewErrorCheck.ChangedDocuments(solution, deleted)];
        checkedDocuments.AddRange((await NewErrorCheck.FindDocumentsMentioningAsync(deleted, projectId, symbol.Name, cancellationToken).ConfigureAwait(false))
            .Where(id => deleted.GetDocument(id) is not null));
        ImmutableArray<Diagnostic> errors = await NewErrorCheck.FindAsync(solution, deleted, checkedDocuments, cancellationToken).ConfigureAwait(false);
        if (!errors.IsEmpty)
        {
            TextReport report = new(_session);
            report.Line($"Not deleted: deleting {what} would cause {RefactoringCommit.Count(errors.Length, "compiler error")}:");
            report.List(errors, options.Limit, (r, d) => r.Location(d.Location, $"{d.Id}: {d.GetMessage(System.Globalization.CultureInfo.InvariantCulture)}"));
            return report.ToString();
        }

        return await RefactoringCommit.RunAsync(_session, solution, deleted, plan, options.Preview, cancellationToken).ConfigureAwait(false);
    }

    private string? CheckDeletable(ISymbol symbol, Solution solution)
    {
        string what = RefactoringTargets.Describe(symbol);
        if (symbol is INamespaceSymbol)
        {
            return $"Cannot delete namespace {symbol.ToDisplayString()}: delete its types one by one.";
        }

        if (symbol is ILocalSymbol or IParameterSymbol or ITypeParameterSymbol or IRangeVariableSymbol or ILabelSymbol)
        {
            return $"Cannot delete {what}: safe_delete removes types and members; edit the code around a {SymbolFormat.GetKind(symbol)} directly.";
        }

        if (symbol is IMethodSymbol { MethodKind: MethodKind.LocalFunction or MethodKind.AnonymousFunction })
        {
            return $"Cannot delete {what}: safe_delete removes types and members; edit the method that contains it.";
        }

        return RefactoringTargets.CheckEditable(symbol, solution, _session, "delete");
    }

    /// <summary>Refuses members other code overrides or implements, and members that implement an abstract or interface member.</summary>
    private static async Task<string?> CheckOverridesAsync(ISymbol symbol, Solution solution, CancellationToken cancellationToken)
    {
        string what = RefactoringTargets.Describe(symbol);
        if (symbol is IMethodSymbol or IPropertySymbol or IEventSymbol)
        {
            List<ISymbol> dependents = [.. await SymbolFinder.FindOverridesAsync(symbol, solution, cancellationToken: cancellationToken).ConfigureAwait(false)];
            if (symbol.ContainingType?.TypeKind == TypeKind.Interface || symbol.IsAbstract)
            {
                dependents.AddRange(await SymbolFinder.FindImplementationsAsync(symbol, solution, cancellationToken: cancellationToken).ConfigureAwait(false));
            }

            if (dependents.Count > 0)
            {
                return $"Not deleted: {what} is overridden or implemented by {string.Join(", ", dependents.Take(10).Select(RefactoringTargets.Describe))}. Delete those first.";
            }

            if (RefactoringTargets.GetOverriddenAndImplemented(symbol).FirstOrDefault(m => m.IsAbstract) is { } contract)
            {
                return $"Not deleted: {what} implements {RefactoringTargets.Describe(contract)}, which requires it.";
            }
        }

        if (symbol is INamedTypeSymbol type)
        {
            IEnumerable<INamedTypeSymbol> derived = type.TypeKind == TypeKind.Interface
                ? await SymbolFinder.FindImplementationsAsync(type, solution, transitive: false, cancellationToken: cancellationToken).ConfigureAwait(false)
                : await SymbolFinder.FindDerivedClassesAsync(type, solution, transitive: false, cancellationToken: cancellationToken).ConfigureAwait(false);
            List<INamedTypeSymbol> list = [.. derived];
            if (list.Count > 0)
            {
                return $"Not deleted: {what} is the base of {string.Join(", ", list.Take(10).Select(RefactoringTargets.Describe))}. Change those first.";
            }
        }

        return null;
    }

    /// <summary>
    /// Code references of the symbol, and for a type of its members too (an extension method is called without naming its
    /// class), except those inside the symbol's own declarations. Linked documents count once.
    /// </summary>
    private static async Task<ImmutableArray<Location>> FindReferencesAsync(ISymbol symbol, Solution solution, CancellationToken cancellationToken)
    {
        List<(string Path, TextSpan Span)> own = [.. DeclarationRemover.GetDeclarations(symbol).Select(r => (r.SyntaxTree.FilePath, r.Span))];
        List<ISymbol> targets = [symbol];
        if (symbol is INamedTypeSymbol type)
        {
            targets.AddRange(GetMembersDeep(type));
        }
        else if (symbol is IMethodSymbol { PartialImplementationPart: { } implementation })
        {
            targets.Add(implementation);
        }

        IEnumerable<ReferencedSymbol>[] searches = await Task.WhenAll(
            targets.Select(target => SymbolFinder.FindReferencesAsync(target, solution, cancellationToken))).ConfigureAwait(false);
        List<Location> found = [];
        foreach (IEnumerable<ReferencedSymbol> search in searches)
        {
            foreach (ReferencedSymbol referenced in search)
            {
                // The search cascades to the interface members a member implements and to their other implementations;
                // only uses of what the deletion removes count.
                if (!IsDeclaredIn(referenced.Definition, own))
                {
                    continue;
                }

                foreach (ReferenceLocation location in referenced.Locations)
                {
                    string path = location.Document.FilePath ?? string.Empty;
                    TextSpan span = location.Location.SourceSpan;
                    if (!own.Any(o => PathComparer.Instance.Equals(o.Path, path) && o.Span.Contains(span)))
                    {
                        found.Add(location.Location);
                    }
                }
            }
        }

        return [.. found
            .DistinctBy(l => (l.SourceTree?.FilePath, l.SourceSpan))
            .OrderBy(l => l.SourceTree?.FilePath, StringComparer.Ordinal)
            .ThenBy(l => l.SourceSpan.Start)];
    }

    private static bool IsDeclaredIn(ISymbol definition, List<(string Path, TextSpan Span)> declarations) =>
        definition.Locations.Any(l => l.IsInSource
            && declarations.Any(d => PathComparer.Instance.Equals(d.Path, l.SourceTree!.FilePath) && d.Span.Contains(l.SourceSpan)));

    private static IEnumerable<ISymbol> GetMembersDeep(INamedTypeSymbol type)
    {
        foreach (ISymbol member in type.GetMembers().Where(m => !m.IsImplicitlyDeclared))
        {
            yield return member;
            if (member is INamedTypeSymbol nested)
            {
                foreach (ISymbol inner in GetMembersDeep(nested))
                {
                    yield return inner;
                }
            }
        }
    }

    /// <summary>Unity's uses of the symbol that no code reference shows: components and data in assets, messages, UnityEvent calls.</summary>
    private async Task<string?> CheckAssetsAsync(Solution solution, ISymbol symbol, bool force, RefactoringPlan plan, CancellationToken cancellationToken)
    {
        string what = RefactoringTargets.Describe(symbol);
        bool ready = await _assets.IsReadyAsync(cancellationToken).ConfigureAwait(false);
        List<string> blockers = [];
        if (FindEntryPoint(symbol) is { } entryPoint)
        {
            blockers.Add(entryPoint);
        }

        if (symbol is IFieldSymbol { ContainingType.TypeKind: TypeKind.Enum } enumMember && DescribeRenumbering(enumMember) is { } renumbering)
        {
            blockers.Add(renumbering);
        }

        switch (symbol)
        {
            case INamedTypeSymbol type when UnitySymbols.IsMonoBehaviour(type) || UnitySymbols.IsScriptableObject(type):
                if (UnityAssetLookup.GetScriptGuid(type) is { } scriptGuid)
                {
                    if (!ready)
                    {
                        if (!force)
                        {
                            return $"Not deleted: {what} is a Unity script, and the asset index is {_assets.Index.StatusText}, so the scenes, " +
                                "prefabs and assets that may use it were not checked. Pass force=true to delete it anyway.";
                        }

                        plan.Warnings.Add(_assets.NotCheckedWarning);
                        break;
                    }

                    string[] files = [.. _assets.Index.FindReferencingFiles(scriptGuid).Select(r => r.File)];
                    if (files.Length > 0)
                    {
                        return $"Not deleted: assets use the script of {what} (GUID {scriptGuid}): {UnityAssetLookup.JoinFiles(files, 20)}. " +
                            "Remove it from them in Unity first.";
                    }
                }

                break;
            case INamedTypeSymbol type when UnityAssetLookup.CanBeSerializeReference(type) && UnitySymbols.IsSerializableType(type):
                if (!ready)
                {
                    plan.Warnings.Add($"{_assets.NotCheckedWarning} Assets may store {type.Name} by [SerializeReference]; that data is lost with the class.");
                    break;
                }

                IReadOnlyList<SerializeReferenceUsage> stored = await _assets.Index.FindSerializeReferenceUsagesAsync(
                    UnityAssetLookup.GetSerializedClassName(type), UnityAssetLookup.GetSerializedNamespace(type), type.ContainingAssembly.Name, cancellationToken).ConfigureAwait(false);
                if (stored.Count > 0)
                {
                    blockers.Add($"assets store it by [SerializeReference]: {UnityAssetLookup.JoinFiles(stored.Select(u => u.File))}");
                }

                break;
            case IFieldSymbol or IPropertySymbol when UnitySymbols.GetSerializedName(symbol) is { } serializedName && symbol.ContainingType is { } owner
                && (UnitySymbols.IsUnityObject(owner) || UnitySymbols.IsSerializableType(owner)):
                if (!ready)
                {
                    plan.Warnings.Add($"{_assets.NotCheckedWarning} Assets may hold data of the field; it is lost with it.");
                    break;
                }

                // A field of a [Serializable] type is stored inside the scripts that hold the type.
                List<SerializedFieldUsage> holders = await _assets.FindFieldDataAsync(solution, owner, serializedName, cancellationToken).ConfigureAwait(false) ?? [];
                if (holders.Count > 0)
                {
                    blockers.Add($"assets hold data of the field: {UnityAssetLookup.JoinFiles(holders.Select(u => u.File))}");
                }

                break;
            case IMethodSymbol { MethodKind: MethodKind.Ordinary } method when method.ContainingType is { } owner:
                if (UnitySymbols.IsUnityMessage(method))
                {
                    blockers.Add($"Unity calls {method.Name} by name as a message, so it has no code references but runs");
                }

                if (UnitySymbols.CanReceiveAnimationEvent(method))
                {
                    if (!ready)
                    {
                        plan.Warnings.Add($"{_assets.NotCheckedWarning} AnimationEvents in animation clips may call {method.Name} by name.");
                    }
                    else if (await _assets.FindAnimationEventFilesAsync(method.Name, cancellationToken).ConfigureAwait(false) is { Length: > 0 } clips)
                    {
                        blockers.Add($"AnimationEvents call a function named {method.Name} on the animated GameObject (matched by name; the clips name no class): {UnityAssetLookup.JoinFiles(clips)}");
                    }
                }

                if (UnitySymbols.IsUnityObject(owner) && method.DeclaredAccessibility == Accessibility.Public)
                {
                    if (!ready)
                    {
                        plan.Warnings.Add($"{_assets.NotCheckedWarning} UnityEvents in scenes and prefabs may call {method.Name} by name.");
                        break;
                    }

                    string[] callers = await _assets.FindPersistentCallFilesAsync(solution, owner, method.Name, cancellationToken).ConfigureAwait(false);
                    if (callers.Length > 0)
                    {
                        blockers.Add($"UnityEvents in assets call it by name: {UnityAssetLookup.JoinFiles(callers)}");
                    }
                }

                break;
        }

        // A UnityEvent can call a property's setter (m_MethodName: set_Volume); a serialized property may have one too.
        if (symbol is IPropertySymbol property && UnitySymbols.GetUnityEventSetter(property) is { } setter)
        {
            if (!ready)
            {
                plan.Warnings.Add($"{_assets.NotCheckedWarning} UnityEvents in scenes and prefabs may call its setter {setter.Name} by name.");
            }
            else if (await _assets.FindPersistentCallFilesAsync(solution, property.ContainingType, setter.Name, cancellationToken).ConfigureAwait(false) is { Length: > 0 } setterCallers)
            {
                blockers.Add($"UnityEvents in assets call its setter {setter.Name} by name: {UnityAssetLookup.JoinFiles(setterCallers)}");
            }
        }

        if (blockers.Count == 0)
        {
            return null;
        }

        if (!force)
        {
            return $"Not deleted: {what} has no code references, but {string.Join("; ", blockers)}. Pass force=true to delete it anyway.";
        }

        plan.Warnings.AddRange(blockers.Select(b => $"Deleted although {b}."));
        return null;
    }

    /// <summary>
    /// How Unity runs the symbol, or something the deletion of a type removes with it, without a code reference:
    /// <c>[MenuItem]</c>, <c>[RuntimeInitializeOnLoadMethod]</c>, <c>[CustomEditor]</c>, an <c>AssetPostprocessor</c>…
    /// </summary>
    private static string? FindEntryPoint(ISymbol symbol)
    {
        if (UnitySymbols.GetEntryPoint(symbol) is { } own)
        {
            return symbol is INamedTypeSymbol && !own.StartsWith('[')
                ? $"Unity finds and runs it as an {own}, so it has no code references but runs"
                : $"Unity calls it through {own}, so it has no code references but runs";
        }

        if (symbol is INamedTypeSymbol type)
        {
            foreach (ISymbol member in GetMembersDeep(type).Where(m => m is IMethodSymbol or INamedTypeSymbol))
            {
                if (UnitySymbols.GetEntryPoint(member) is { } inner)
                {
                    return $"Unity calls {member.Name} in it through {(inner.StartsWith('[') ? inner : "its base " + inner)}, so it has no code references but runs";
                }
            }
        }

        return null;
    }

    /// <summary>
    /// Why deleting an enum member renumbers the members after it that take their value from it (<c>A, B, C</c> without
    /// <c>B</c> gives <c>C</c> the value 1), or <c>null</c>. Unity stores enum fields by number.
    /// </summary>
    private static string? DescribeRenumbering(IFieldSymbol member)
    {
        if (member.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax() is not EnumMemberDeclarationSyntax { Parent: EnumDeclarationSyntax declaration } deleted)
        {
            return null;
        }

        int index = declaration.Members.IndexOf(deleted);
        decimal? next = index == 0 ? 0 : ValueOf(member.ContainingType, declaration.Members[index - 1]) + 1;
        List<string> shifted = [];
        foreach (EnumMemberDeclarationSyntax following in declaration.Members.Skip(index + 1))
        {
            if (following.EqualsValue is not null || next is null || ValueOf(member.ContainingType, following) is not { } value)
            {
                break;
            }

            if (value != next)
            {
                shifted.Add($"{following.Identifier.ValueText} {value} -> {next}");
            }

            next++;
        }

        return shifted.Count == 0
            ? null
            : $"deleting it renumbers the members after it ({string.Join(", ", shifted.Take(5))}{(shifted.Count > 5 ? ", …" : string.Empty)}), " +
                "and Unity stores enum values in scenes, prefabs, assets and saves by number";
    }

    private static decimal? ValueOf(INamedTypeSymbol enumType, EnumMemberDeclarationSyntax member) =>
        enumType.GetMembers(member.Identifier.ValueText).OfType<IFieldSymbol>().FirstOrDefault()?.ConstantValue is { } value
            ? Convert.ToDecimal(value, System.Globalization.CultureInfo.InvariantCulture)
            : null;

    private async Task AddStringLiteralWarningAsync(Solution solution, ISymbol symbol, ProjectId projectId, RefactoringPlan plan, CancellationToken cancellationToken)
    {
        ImmutableArray<Location> literals = await StringLiteralSearch.FindAsync(solution, projectId, [symbol.Name], cancellationToken).ConfigureAwait(false);
        if (!literals.IsEmpty)
        {
            plan.Warnings.Add($"{RefactoringCommit.Count(literals.Length, "string literal")} say \"{symbol.Name}\" (Invoke, SendMessage, FindProperty…), " +
                $"check them: {UnityAssetLookup.JoinFiles(literals.Select(l => SymbolFormat.FormatLocation(l, _session)))}");
        }
    }
}
