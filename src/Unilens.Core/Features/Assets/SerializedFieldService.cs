using Microsoft.CodeAnalysis;
using Unilens.Assets;
using Unilens.Output;
using Unilens.Symbols;
using Unilens.Unity;
using Unilens.Workspace;

namespace Unilens.Features.Assets;

/// <summary>
/// The work of <c>find_serialized_field_usages</c>: how Unity serializes a field (its key, <c>[FormerlySerializedAs]</c>
/// names) and which scenes, prefabs and assets store a value or a prefab override for it, including fields of
/// <c>[Serializable]</c> types held by scripts.
/// </summary>
public sealed class SerializedFieldService
{
    private const string FormerlySerializedAsAttribute = "UnityEngine.Serialization.FormerlySerializedAsAttribute";
    private const string SerializeReferenceAttribute = "UnityEngine.SerializeReference";
    private const string SerializeFieldAttribute = "UnityEngine.SerializeField";
    private const string NonSerializedAttribute = "System.NonSerializedAttribute";

    // How many [Serializable] types deep a field is followed to the script that holds it.
    private const int MaxOwnerDepth = 3;

    private readonly ProjectSession _session;
    private readonly SymbolResolver _resolver;
    private readonly IUnityAssetIndex _assets;

    public SerializedFieldService(ProjectSession session, SymbolResolver resolver, IUnityAssetIndex assets)
    {
        _session = session;
        _resolver = resolver;
        _assets = assets;
    }

    /// <summary>Answers <c>find_serialized_field_usages</c> for a field or property addressed by <paramref name="query"/>.</summary>
    public async Task<string> FindAsync(Solution solution, SymbolQuery query, int limit, CancellationToken cancellationToken)
    {
        if (await AssetIndexWait.GetNotReadyMessageAsync(_assets, cancellationToken).ConfigureAwait(false) is { } notReady)
        {
            return notReady;
        }

        SymbolResolution resolution = await _resolver.ResolveAsync(solution, query, cancellationToken).ConfigureAwait(false);
        if (resolution is SymbolResolution.Ambiguous ambiguous)
        {
            // A name shared by a field and other members: the serialized field is what this tool is about.
            ISymbol[] fields = [.. ambiguous.Candidates.Where(c => UnitySymbols.GetSerializedName(c) is not null)];
            if (fields.Length != 1)
            {
                return _resolver.FormatFailure(resolution);
            }

            resolution = new SymbolResolution.Found(fields[0], solution.Projects.First());
        }

        return resolution is SymbolResolution.Found found
            ? await DescribeAsync(solution, found.Symbol, limit, cancellationToken).ConfigureAwait(false)
            : _resolver.FormatFailure(resolution);
    }

    /// <summary>The Unity facts and asset usages of a field or property (the index must be ready).</summary>
    internal async Task<string> DescribeAsync(Solution solution, ISymbol symbol, int limit, CancellationToken cancellationToken)
    {
        string name = SymbolFormat.GetQualifiedName(symbol);
        IFieldSymbol? field = symbol switch
        {
            IFieldSymbol f => f,
            IPropertySymbol p => p.ContainingType.GetMembers().OfType<IFieldSymbol>().FirstOrDefault(f => SymbolEqualityComparer.Default.Equals(f.AssociatedSymbol, p)),
            _ => null,
        };
        if (field is null)
        {
            return symbol is IPropertySymbol
                ? $"{name} is a property with a body: Unity serializes fields only (and auto-properties marked [field: SerializeField])."
                : $"{name} is a {SymbolFormat.GetKind(symbol)}, not a field. Pass a field, or an auto-property marked [field: SerializeField].";
        }

        string? serializedName = UnitySymbols.GetSerializedName(field);
        if (serializedName is null)
        {
            return $"{name} is not serialized by Unity: {ExplainNotSerialized(field)}. No asset stores it.";
        }

        List<string> oldNames = [.. field.GetAttributes()
            .Where(a => a.AttributeClass is { } c && SymbolFormat.GetQualifiedName(c) == FormerlySerializedAsAttribute)
            .Select(a => a.ConstructorArguments.FirstOrDefault().Value as string)
            .OfType<string>()
            .Where(n => n.Length > 0 && n != serializedName)
            .Distinct(StringComparer.Ordinal)];
        TextReport report = new(_session);
        string facts = $"{name} ({field.Type.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat)}) is serialized as \"{serializedName}\"";
        if (UnitySymbols.HasAttribute(field, SerializeReferenceAttribute))
        {
            facts += ", by [SerializeReference]";
        }

        if (oldNames.Count > 0)
        {
            facts += $"; [FormerlySerializedAs] {string.Join(", ", oldNames.Select(n => $"\"{n}\""))}: data under the old names is searched too";
        }

        report.Line(facts + ".");
        UnityAssetIndex index = (UnityAssetIndex)_assets;
        List<string> names = [serializedName, .. oldNames];
        INamedTypeSymbol containing = field.ContainingType;
        if (UnitySymbols.IsUnityObject(containing))
        {
            await AppendOwnerAsync(index, report, solution, containing, string.Empty, names, limit, cancellationToken).ConfigureAwait(false);
            return report.ToString();
        }

        List<(INamedTypeSymbol Owner, string Path)> owners = await SerializedFieldHolders.FindAsync(solution, containing, MaxOwnerDepth, cancellationToken).ConfigureAwait(false);
        List<(INamedTypeSymbol Type, SerializeReferenceUsage Usage)> records = [];
        foreach (INamedTypeSymbol stored in await SerializedFieldHolders.FindSerializeReferenceTypesAsync(solution, containing, cancellationToken).ConfigureAwait(false))
        {
            string? ns = stored.ContainingNamespace is { IsGlobalNamespace: false } containingNamespace ? containingNamespace.ToDisplayString() : null;
            IReadOnlyList<SerializeReferenceUsage> usages = await index.FindSerializeReferenceUsagesAsync(
                AssetReferenceService.GetManagedClassName(stored), ns, stored.ContainingAssembly.Name, cancellationToken).ConfigureAwait(false);
            records.AddRange(usages.Select(u => (stored, u)));
        }

        if (owners.Count == 0)
        {
            report.Line(records.Count == 0
                ? $"No Unity script holds a {containing.Name} in a serialized field and no asset has a [SerializeReference] record of it, so no scene, prefab or asset stores this field."
                : $"No Unity script holds a {containing.Name} in a serialized field by value.");
        }

        foreach ((INamedTypeSymbol owner, string path) in owners)
        {
            report.Line($"Inside {owner.Name}.{path}:");
            await AppendOwnerAsync(index, report, solution, owner, path + ".", names, limit, cancellationToken).ConfigureAwait(false);
        }

        if (records.Count > 0)
        {
            // Unity writes every field of the class into each record's data, so each record stores this field.
            int files = records.Select(r => r.Usage.File).Distinct(PathComparer.Instance).Count();
            int count = records.Sum(r => r.Usage.Count);
            report.Line($"[SerializeReference] records of {string.Join(", ", records.Select(r => r.Type.Name).Distinct(StringComparer.Ordinal))} store it: " +
                $"{count} {(count == 1 ? "record" : "records")} in {files} {(files == 1 ? "file" : "files")}:");
            report.List(records, limit, (r, record) =>
                r.Line($"  {record.Usage.File}  {record.Usage.Count}{(SymbolEqualityComparer.Default.Equals(record.Type, containing.OriginalDefinition) ? string.Empty : $" ({record.Type.Name})")}"));
        }

        return report.ToString();
    }

    private static string ExplainNotSerialized(IFieldSymbol field)
    {
        if (field.IsConst)
        {
            return "it is a constant";
        }

        if (field.IsStatic)
        {
            return "it is static";
        }

        if (field.IsReadOnly)
        {
            return "it is readonly";
        }

        if (UnitySymbols.HasAttribute(field, NonSerializedAttribute))
        {
            return "it is marked [NonSerialized]";
        }

        bool marked = UnitySymbols.HasAttribute(field, SerializeFieldAttribute) || UnitySymbols.HasAttribute(field, SerializeReferenceAttribute);
        if (!marked && field.AssociatedSymbol is IPropertySymbol)
        {
            return "it is an auto-property without [field: SerializeField]";
        }

        if (!marked && field.DeclaredAccessibility != Accessibility.Public)
        {
            return "it is not public and has no [SerializeField]";
        }

        if (!UnitySymbols.IsSerializableType(field.ContainingType))
        {
            return $"{field.ContainingType.Name} is neither a Unity object nor [Serializable]";
        }

        return $"Unity cannot serialize its type {field.Type.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat)}";
    }

    private async Task AppendOwnerAsync(UnityAssetIndex index, TextReport report, Solution solution, INamedTypeSymbol owner, string prefix, List<string> names, int limit, CancellationToken cancellationToken)
    {
        UnityScriptLocator locator = new(_session, index);
        IReadOnlyList<UnityScript> scripts = await locator.LocateWithSubclassesAsync(owner, solution, cancellationToken).ConfigureAwait(false);
        if (scripts.Count == 0)
        {
            string reason = locator.Locate(owner, out string? problem) is null && problem is not null ? problem : $"{owner.Name} has no script asset";
            report.Line($"No asset can store it: {reason}");
            return;
        }

        string scriptList = string.Join(", ", scripts.Take(5).Select(s => $"{s.Type.Name} ({s.Path})")) + (scripts.Count > 5 ? $", and {scripts.Count - 5} more" : string.Empty);
        List<string> paths = [.. names.Select(n => prefix + n)];
        FieldUsages found = await new AssetUsageFinder(index).FindFieldUsagesAsync([.. scripts.Select(s => s.Guid)], paths, cancellationToken).ConfigureAwait(false);
        IReadOnlyList<FieldUsage> usages = found.Usages;
        string missing = found.ObjectsWithoutValue > 0
            ? $" {found.ObjectsWithoutValue} of {found.ObjectCount} objects of the {(scripts.Count == 1 ? "script" : "scripts")} have no saved value yet (they use the default until saved)."
            : string.Empty;
        string cut = found.InstanceSearchCut ? $" (the search for prefab instances stopped after {AssetUsageFinder.MaxInstanceSearchFiles} files)" : string.Empty;
        if (usages.Count == 0)
        {
            report.Line($"Scripts: {scriptList}. No scene, prefab or asset stores a value or an override of it.{missing}{cut}");
            return;
        }

        int files = usages.Select(u => u.File).Distinct(PathComparer.Instance).Count();
        int values = usages.Sum(u => u.Values);
        int overrides = usages.Sum(u => u.Overrides);
        report.Line($"Scripts: {scriptList}. {files} {(files == 1 ? "file" : "files")}: {values} {(values == 1 ? "value" : "values")}, " +
            $"{overrides} prefab {(overrides == 1 ? "override" : "overrides")}.{missing}{cut}");
        report.List(usages, limit, (r, usage) =>
        {
            List<string> notes = [];
            if (usage.Values > 0)
            {
                notes.Add(usage.Values == 1 ? "1 value" : $"{usage.Values} values");
            }

            if (usage.Overrides > 0)
            {
                notes.Add((usage.Overrides == 1 ? "1 override" : $"{usage.Overrides} overrides") + (usage.OverrideValue is { Length: > 0 } value ? $" = {value}" : string.Empty));
            }

            if (usage.Name != paths[0])
            {
                notes.Add($"old name {usage.Name}");
            }

            r.Location(_session.ToAbsolutePath(usage.File), usage.Line, usage.Column, usage.LineText, string.Join(", ", notes));
        });
    }
}

/// <summary>Waits for the asset index on behalf of a tool and explains why it is not there.</summary>
internal static class AssetIndexWait
{
    /// <summary><c>null</c> when the index is ready; otherwise the text a tool returns.</summary>
    public static async Task<string?> GetNotReadyMessageAsync(IUnityAssetIndex assets, CancellationToken cancellationToken)
    {
        if (assets is not UnityAssetIndex index)
        {
            return $"The asset index is unavailable: {assets.StatusText}.";
        }

        if (index.State == AssetIndexState.Disabled)
        {
            return "The asset index is off: assets.enabled is false in unilens.json. Set it to true and run `unilens stop` to use asset queries.";
        }

        if (await index.WaitUntilReadyAsync(index.WaitTimeout, cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        return index.State == AssetIndexState.Failed
            ? $"The asset index failed: {index.StatusText}. reload_workspace rebuilds it."
            : $"The asset index is not ready yet ({index.StatusText}). Try again in a few seconds.";
    }
}
