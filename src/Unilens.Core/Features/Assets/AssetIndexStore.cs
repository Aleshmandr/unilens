namespace Unilens.Features.Assets;

/// <summary>A file id with a count.</summary>
internal readonly record struct FileCount(int FileId, int Count);

/// <summary>
/// The data of the asset index: GUID ↔ asset path from <c>.meta</c> files, and the references, persistent call method
/// names, AnimationEvent function names and <c>[SerializeReference]</c> types of every scanned file, forward (per file)
/// and reverse (per GUID or name). Paths are relative to the project root with forward slashes. Not thread-safe:
/// <see cref="UnityAssetIndex"/> guards it.
/// </summary>
internal sealed class AssetIndexStore
{
    private readonly Dictionary<string, int> _fileIds = new(PathComparer.Instance);
    private readonly List<IndexedFile?> _files = [];
    private readonly Stack<int> _freeIds = new();
    private readonly Dictionary<AssetGuid, string> _guidToPath = [];
    private readonly Dictionary<string, AssetGuid> _pathToGuid = new(PathComparer.Instance);
    // Every path that claims a GUID more than one path claims; _guidToPath maps such a GUID to the first in ordinal order.
    private readonly Dictionary<AssetGuid, List<string>> _duplicatePaths = [];
    private readonly Dictionary<AssetGuid, List<FileCount>> _referencedBy = [];
    private readonly Dictionary<string, List<FileCount>> _methodFiles = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<FileCount>> _managedTypeFiles = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<FileCount>> _animationEventFiles = new(StringComparer.Ordinal);
    private readonly Dictionary<AssetGuid, string> _packageGuidToPath = [];
    private readonly Dictionary<string, AssetGuid> _packagePathToGuid = new(PathComparer.Instance);
    private ILookup<string, string>? _packageScriptsByFileName;

    /// <summary>Assets (and folders) with a GUID from a <c>.meta</c> file in the indexed folders.</summary>
    public int AssetCount => _guidToPath.Count;

    /// <summary>Package assets with a GUID, from <c>Library/PackageCache</c>; used to name what assets refer to.</summary>
    public int PackageAssetCount => _packageGuidToPath.Count;

    /// <summary>The package folders of <c>Library/PackageCache</c> when the package GUIDs were read, to see when they change.</summary>
    public string PackageFingerprint { get; set; } = string.Empty;

    /// <summary>Scanned text files, <c>.meta</c> files included.</summary>
    public int FileCount => _fileIds.Count;

    /// <summary>All GUID references in all scanned files.</summary>
    public long ReferenceCount { get; private set; }

    /// <summary>GUIDs that more than one <c>.meta</c> file claims (Unity would give the copies new GUIDs on import).</summary>
    public int DuplicateGuidCount => _duplicatePaths.Count;

    /// <summary>Adds, replaces or (with <paramref name="content"/> <c>null</c>) removes a scanned file.</summary>
    public void SetFile(string path, ScannedContent? content)
    {
        bool isMeta = path.EndsWith(".meta", StringComparison.OrdinalIgnoreCase);
        RemoveFileData(path);
        if (isMeta)
        {
            RemoveGuidOf(path[..^".meta".Length]);
        }

        if (content is null)
        {
            return;
        }

        if (isMeta && content.OwnGuid is { } guid)
        {
            SetGuid(path[..^".meta".Length], guid);
        }

        if (content.References.Length == 0 && content.MethodNames.Length == 0 && content.ManagedTypes.Length == 0 && content.AnimationEvents.Length == 0)
        {
            return;
        }

        int id = _freeIds.Count > 0 ? _freeIds.Pop() : _files.Count;
        IndexedFile file = new(path, content.References, content.MethodNames, content.ManagedTypes, content.AnimationEvents);
        if (id == _files.Count)
        {
            _files.Add(file);
        }
        else
        {
            _files[id] = file;
        }

        _fileIds[path] = id;
        foreach (GuidCount reference in content.References)
        {
            GetOrAdd(_referencedBy, reference.Guid).Add(new FileCount(id, reference.Count));
            ReferenceCount += reference.Count;
        }

        foreach (NameCount method in content.MethodNames)
        {
            GetOrAdd(_methodFiles, method.Name).Add(new FileCount(id, method.Count));
        }

        foreach (NameCount type in content.ManagedTypes)
        {
            GetOrAdd(_managedTypeFiles, type.Name).Add(new FileCount(id, type.Count));
        }

        foreach (NameCount function in content.AnimationEvents)
        {
            GetOrAdd(_animationEventFiles, function.Name).Add(new FileCount(id, function.Count));
        }
    }

    /// <summary>Removes every file and GUID below the given folders (deleted or moved folders, or paths that may have been ones).</summary>
    public void RemoveUnder(IReadOnlyCollection<string> folders)
    {
        if (folders.Count == 0)
        {
            return;
        }

        HashSet<string> set = new(folders.Select(f => f.TrimEnd('/')), PathComparer.Instance);
        foreach (string file in _fileIds.Keys.Where(p => IsUnderAny(p, set)).ToList())
        {
            SetFile(file, null);
        }

        foreach (string asset in _pathToGuid.Keys.Where(p => IsUnderAny(p, set)).ToList())
        {
            RemoveGuidOf(asset);
        }
    }

    /// <summary>Records the GUIDs of package assets (<c>Library/PackageCache</c>), replacing the previous ones.</summary>
    public void SetPackageGuids(IEnumerable<(string Path, AssetGuid Guid)> assets)
    {
        _packageGuidToPath.Clear();
        _packagePathToGuid.Clear();
        _packageScriptsByFileName = null;
        foreach ((string path, AssetGuid guid) in assets)
        {
            _packageGuidToPath.TryAdd(guid, path);
            _packagePathToGuid[path] = guid;
        }
    }

    public AssetGuid? GetGuid(string path) =>
        _pathToGuid.TryGetValue(path, out AssetGuid guid) || _packagePathToGuid.TryGetValue(path, out guid) ? guid : null;

    public string? GetPath(AssetGuid guid) =>
        _guidToPath.TryGetValue(guid, out string? path) || _packageGuidToPath.TryGetValue(guid, out path) ? path : null;

    /// <summary>Scripts in packages whose file name is <paramref name="fileName"/> (for types compiled into package assemblies).</summary>
    public IReadOnlyList<string> FindPackageScripts(string fileName)
    {
        _packageScriptsByFileName ??= _packagePathToGuid.Keys
            .Where(p => p.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
            .ToLookup(p => p[(p.LastIndexOf('/') + 1)..], StringComparer.OrdinalIgnoreCase);
        return [.. _packageScriptsByFileName[fileName]];
    }

    /// <summary>Files that reference <paramref name="guid"/>, with counts, sorted by path.</summary>
    public List<(string Path, int Count)> GetReferencingFiles(AssetGuid guid) => Resolve(_referencedBy.GetValueOrDefault(guid));

    /// <summary>Files with persistent calls of <paramref name="methodName"/>, with counts, sorted by path.</summary>
    public List<(string Path, int Count)> GetFilesWithMethod(string methodName) => Resolve(_methodFiles.GetValueOrDefault(methodName));

    /// <summary>Files with AnimationEvents that call <paramref name="functionName"/>, with counts, sorted by path.</summary>
    public List<(string Path, int Count)> GetFilesWithAnimationEvent(string functionName) => Resolve(_animationEventFiles.GetValueOrDefault(functionName));

    /// <summary>Files with <c>[SerializeReference]</c> records of a type key, with counts, sorted by path.</summary>
    public List<(string Path, int Count)> GetFilesWithManagedType(string key) => Resolve(_managedTypeFiles.GetValueOrDefault(key));

    /// <summary>What a scanned file references, or an empty list.</summary>
    public IReadOnlyList<GuidCount> GetReferences(string path) =>
        _fileIds.TryGetValue(path, out int id) ? _files[id]!.References : [];

    private static bool IsUnderAny(string path, HashSet<string> folders)
    {
        for (int slash = path.LastIndexOf('/'); slash > 0; slash = path.LastIndexOf('/', slash - 1))
        {
            if (folders.Contains(path[..slash]))
            {
                return true;
            }
        }

        return false;
    }

    private static List<T> GetOrAdd<TKey, T>(Dictionary<TKey, List<T>> map, TKey key)
        where TKey : notnull
    {
        if (!map.TryGetValue(key, out List<T>? list))
        {
            list = [];
            map[key] = list;
        }

        return list;
    }

    private static void RemoveFrom<TKey>(Dictionary<TKey, List<FileCount>> map, TKey key, int id)
        where TKey : notnull
    {
        if (map.TryGetValue(key, out List<FileCount>? list))
        {
            list.RemoveAll(f => f.FileId == id);
            if (list.Count == 0)
            {
                map.Remove(key);
            }
        }
    }

    private List<(string Path, int Count)> Resolve(List<FileCount>? files)
    {
        if (files is null)
        {
            return [];
        }

        List<(string Path, int Count)> result = [.. files.Select(f => (_files[f.FileId]!.Path, f.Count))];
        result.Sort((a, b) => string.CompareOrdinal(a.Path, b.Path));
        return result;
    }

    private void RemoveFileData(string path)
    {
        if (!_fileIds.Remove(path, out int id))
        {
            return;
        }

        IndexedFile file = _files[id]!;
        foreach (GuidCount reference in file.References)
        {
            RemoveFrom(_referencedBy, reference.Guid, id);
            ReferenceCount -= reference.Count;
        }

        foreach (NameCount method in file.MethodNames)
        {
            RemoveFrom(_methodFiles, method.Name, id);
        }

        foreach (NameCount type in file.ManagedTypes)
        {
            RemoveFrom(_managedTypeFiles, type.Name, id);
        }

        foreach (NameCount function in file.AnimationEvents)
        {
            RemoveFrom(_animationEventFiles, function.Name, id);
        }

        _files[id] = null;
        _freeIds.Push(id);
    }

    private void SetGuid(string assetPath, AssetGuid guid)
    {
        _pathToGuid[assetPath] = guid;
        if (!_guidToPath.TryGetValue(guid, out string? existing) || PathComparer.Instance.Equals(existing, assetPath))
        {
            _guidToPath[guid] = assetPath;
            return;
        }

        List<string> paths = GetOrAdd(_duplicatePaths, guid);
        if (paths.Count == 0)
        {
            paths.Add(existing);
        }

        if (!paths.Contains(assetPath, PathComparer.Instance))
        {
            paths.Add(assetPath);
        }

        // The first path in ordinal order wins, so the answer does not depend on the scan order.
        _guidToPath[guid] = FirstInOrdinalOrder(paths);
    }

    private void RemoveGuidOf(string assetPath)
    {
        if (!_pathToGuid.Remove(assetPath, out AssetGuid guid))
        {
            return;
        }

        if (_duplicatePaths.TryGetValue(guid, out List<string>? paths))
        {
            // Another copy still claims the GUID (Unity gave this one a new GUID, or it was deleted): it maps to the rest.
            paths.RemoveAll(p => PathComparer.Instance.Equals(p, assetPath));
            if (paths.Count < 2)
            {
                _duplicatePaths.Remove(guid);
            }

            if (paths.Count == 0)
            {
                _guidToPath.Remove(guid);
            }
            else
            {
                _guidToPath[guid] = FirstInOrdinalOrder(paths);
            }

            return;
        }

        if (_guidToPath.TryGetValue(guid, out string? mapped) && PathComparer.Instance.Equals(mapped, assetPath))
        {
            _guidToPath.Remove(guid);
        }
    }

    private static string FirstInOrdinalOrder(List<string> paths) => paths.Aggregate((a, b) => string.CompareOrdinal(a, b) <= 0 ? a : b);

    private sealed record IndexedFile(string Path, GuidCount[] References, NameCount[] MethodNames, NameCount[] ManagedTypes, NameCount[] AnimationEvents);
}
