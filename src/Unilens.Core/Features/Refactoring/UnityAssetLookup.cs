using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.FindSymbols;
using Unilens.Assets;
using Unilens.Unity;

namespace Unilens.Features.Refactoring;

/// <summary>The asset questions refactorings ask, over <see cref="IUnityAssetIndex"/>, with the script GUIDs of types.</summary>
public sealed class UnityAssetLookup
{
    /// <summary>How many levels of <c>[Serializable]</c> types are followed to the scripts that hold a field.</summary>
    public const int MaxHolderDepth = 3;

    /// <summary>How long a refactoring waits for an asset index that is still being built.</summary>
    public static readonly TimeSpan BuildWait = TimeSpan.FromSeconds(30);

    private readonly IUnityAssetIndex _index;

    public UnityAssetLookup(IUnityAssetIndex index)
    {
        _index = index;
    }

    /// <summary>Whether the index can answer; waits a bounded time while it is being built.</summary>
    public async Task<bool> IsReadyAsync(CancellationToken cancellationToken)
    {
        return _index.State switch
        {
            AssetIndexState.Ready => true,
            AssetIndexState.Building => await _index.WaitUntilReadyAsync(BuildWait, cancellationToken).ConfigureAwait(false),
            _ => false,
        };
    }

    /// <summary>A warning for when the index cannot answer.</summary>
    public string NotCheckedWarning => $"Assets were not checked: the asset index is {_index.StatusText}.";

    public IUnityAssetIndex Index => _index;

    /// <summary>
    /// The GUID of the script that holds <paramref name="type"/>: the <c>.meta</c> of the file named after the type
    /// (Unity's rule for <c>MonoBehaviour</c> and <c>ScriptableObject</c> scripts), or <c>null</c>.
    /// </summary>
    public static string? GetScriptGuid(INamedTypeSymbol type)
    {
        INamedTypeSymbol outermost = type;
        while (outermost.ContainingType is { } containing)
        {
            outermost = containing;
        }

        foreach (Location location in outermost.Locations.Where(l => l.IsInSource))
        {
            string path = location.SourceTree!.FilePath;
            if (string.Equals(Path.GetFileNameWithoutExtension(path), outermost.Name, StringComparison.Ordinal))
            {
                return UnityMetaFiles.GetScriptGuid(path);
            }
        }

        return null;
    }

    /// <summary>The script GUIDs of a Unity object type and of the scripts derived from it (they serialize its fields too).</summary>
    public static async Task<HashSet<string>> GetScriptGuidsAsync(Solution solution, INamedTypeSymbol type, CancellationToken cancellationToken)
    {
        HashSet<string> guids = new(StringComparer.Ordinal);
        IEnumerable<INamedTypeSymbol> derived = await SymbolFinder.FindDerivedClassesAsync(type, solution, transitive: true, cancellationToken: cancellationToken).ConfigureAwait(false);
        foreach (INamedTypeSymbol candidate in derived.Prepend(type))
        {
            if (GetScriptGuid(candidate) is { } guid)
            {
                guids.Add(guid);
            }
        }

        return guids;
    }

    /// <summary>
    /// The assets that hold data of the serialized field <paramref name="serializedName"/> of <paramref name="owner"/>: data
    /// of the scripts of a Unity object, or for a <c>[Serializable]</c> class or struct, data inside the scripts whose
    /// serialized fields hold it (<c>stats.armor</c>) and the <c>[SerializeReference]</c> records of the class and its
    /// subclasses (every record holds all fields of its class). <c>null</c> when Unity stores the owner in no asset.
    /// </summary>
    public async Task<List<SerializedFieldUsage>?> FindFieldDataAsync(Solution solution, INamedTypeSymbol owner, string serializedName, CancellationToken cancellationToken)
    {
        List<(INamedTypeSymbol Script, string Path)> scripts;
        if (UnitySymbols.IsUnityObject(owner))
        {
            scripts = [(owner, serializedName)];
        }
        else if (UnitySymbols.IsSerializableType(owner))
        {
            scripts = [.. (await SerializedFieldHolders.FindAsync(solution, owner, MaxHolderDepth, cancellationToken).ConfigureAwait(false))
                .Select(h => (h.Owner, h.Path + "." + serializedName))];
        }
        else
        {
            return null;
        }

        List<SerializedFieldUsage> usages = [];
        foreach ((INamedTypeSymbol script, string path) in scripts)
        {
            foreach (string guid in await GetScriptGuidsAsync(solution, script, cancellationToken).ConfigureAwait(false))
            {
                usages.AddRange(await _index.FindSerializedFieldUsagesAsync(guid, path, cancellationToken).ConfigureAwait(false));
            }
        }

        if (!UnitySymbols.IsUnityObject(owner))
        {
            foreach (INamedTypeSymbol stored in await SerializedFieldHolders.FindSerializeReferenceTypesAsync(solution, owner, cancellationToken).ConfigureAwait(false))
            {
                IReadOnlyList<SerializeReferenceUsage> records = await _index.FindSerializeReferenceUsagesAsync(
                    GetSerializedClassName(stored), GetSerializedNamespace(stored), stored.ContainingAssembly.Name, cancellationToken).ConfigureAwait(false);
                usages.AddRange(records.Select(r => new SerializedFieldUsage(r.File, r.Count, InPrefabOverrides: false)));
            }
        }

        return usages;
    }

    /// <summary>
    /// The assets whose UnityEvents call <paramref name="methodName"/> (a method, or <c>set_X</c> for a property setter)
    /// on <paramref name="owner"/> or a script derived from it.
    /// </summary>
    public async Task<string[]> FindPersistentCallFilesAsync(Solution solution, INamedTypeSymbol owner, string methodName, CancellationToken cancellationToken)
    {
        HashSet<string> guids = await GetScriptGuidsAsync(solution, owner, cancellationToken).ConfigureAwait(false);
        IReadOnlyList<PersistentCallUsage> calls = await _index.FindPersistentCallsAsync(methodName, cancellationToken).ConfigureAwait(false);
        return [.. calls.Where(c => c.TargetScriptGuid is null || guids.Contains(c.TargetScriptGuid)).Select(c => c.File)];
    }

    /// <summary>The animation clips and model import settings whose AnimationEvents call <paramref name="functionName"/> by name.</summary>
    public async Task<string[]> FindAnimationEventFilesAsync(string functionName, CancellationToken cancellationToken) =>
        [.. (await _index.FindAnimationEventsAsync(functionName, cancellationToken).ConfigureAwait(false)).Select(e => e.File)];

    /// <summary>The metadata class name Unity writes for <c>[SerializeReference]</c> data: nested classes as <c>Outer/Inner</c>.</summary>
    public static string GetSerializedClassName(INamedTypeSymbol type)
    {
        string name = type.MetadataName;
        for (INamedTypeSymbol? containing = type.ContainingType; containing is not null; containing = containing.ContainingType)
        {
            name = containing.MetadataName + "/" + name;
        }

        return name;
    }

    /// <summary>The namespace Unity writes for <c>[SerializeReference]</c> data, or <c>null</c> for the global namespace.</summary>
    public static string? GetSerializedNamespace(INamedTypeSymbol type) =>
        type.ContainingNamespace is { IsGlobalNamespace: false } ns ? ns.ToDisplayString() : null;

    /// <summary>Whether Unity may store instances of the type by <c>[SerializeReference]</c>: a non-Unity-object class or struct.</summary>
    public static bool CanBeSerializeReference(INamedTypeSymbol type) =>
        type.TypeKind is TypeKind.Class or TypeKind.Struct && !type.IsStatic && !UnitySymbols.IsUnityObject(type);

    /// <summary>Asset files formatted for a warning line: <c>a.prefab, b.unity (+3 more)</c>.</summary>
    public static string JoinFiles(IEnumerable<string> files, int limit = 5)
    {
        List<string> distinct = [.. files.Distinct(StringComparer.Ordinal)];
        string shown = string.Join(", ", distinct.Take(limit));
        return distinct.Count > limit ? $"{shown} (+{distinct.Count - limit} more)" : shown;
    }
}
