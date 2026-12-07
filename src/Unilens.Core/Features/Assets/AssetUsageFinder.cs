using System.Collections.Concurrent;
using Unilens.Assets;

namespace Unilens.Features.Assets;

/// <summary>An object of a script in an asset: a component on a GameObject, or a ScriptableObject or other asset object.</summary>
/// <param name="File">The scene, prefab or asset, relative to the project root.</param>
/// <param name="FileId">The local file id of the object (<c>--- !u!114 &amp;fileId</c>).</param>
/// <param name="ObjectName">The GameObject's name for a component, the object's <c>m_Name</c> otherwise.</param>
/// <param name="ObjectPath">The GameObject's hierarchy path (<c>Canvas/Panel/Button</c>) for a component, the name otherwise.</param>
/// <param name="ScriptGuid">The script's GUID.</param>
/// <param name="IsComponent">Whether the object is a component on a GameObject.</param>
internal sealed record ScriptObject(string File, long FileId, string ObjectName, string ObjectPath, string ScriptGuid, bool IsComponent);

/// <summary>A prefab instance whose prefab (directly or through nested prefabs and variants) has a component of the script.</summary>
/// <param name="File">The scene or prefab holding the instance.</param>
/// <param name="FileId">The local file id of the <c>PrefabInstance</c>.</param>
/// <param name="Path">The instance's hierarchy path in <paramref name="File"/>.</param>
/// <param name="SourcePrefab">The prefab it is an instance of.</param>
/// <param name="IsVariant">Whether <paramref name="File"/> is a prefab variant of <paramref name="SourcePrefab"/> (the instance is its root).</param>
internal sealed record PrefabInstanceUsage(string File, long FileId, string Path, string SourcePrefab, bool IsVariant);

/// <summary>Where a script is used.</summary>
/// <param name="Objects">Components and asset objects of the script.</param>
/// <param name="Instances">Prefab instances that bring the script with their prefab.</param>
/// <param name="OtherFiles">Files that reference the script's GUID without an object of it (fields holding the script, import settings).</param>
/// <param name="PrefabGuids">The prefabs that hold the script, directly or through nested prefabs and variants.</param>
/// <param name="InstanceSearchCut">Whether the search for prefab instances stopped at its file limit.</param>
internal sealed record ScriptUsages(
    IReadOnlyList<ScriptObject> Objects,
    IReadOnlyList<PrefabInstanceUsage> Instances,
    IReadOnlyList<(string Path, int Count)> OtherFiles,
    IReadOnlySet<string> PrefabGuids,
    bool InstanceSearchCut);

/// <summary>Values and prefab overrides of a serialized field in one file.</summary>
/// <param name="File">The asset, relative to the project root.</param>
/// <param name="Name">The serialized name (or <c>owner.field</c> path) that matched.</param>
/// <param name="Values">Objects of the script in the file that store a value for the field.</param>
/// <param name="Overrides">Prefab instance modifications of the field.</param>
/// <param name="Line">The 1-based line of the first match.</param>
/// <param name="Column">The 1-based column where the text of that line starts.</param>
/// <param name="LineText">The text of that line.</param>
/// <param name="OverrideValue">The value of the first override, when there is one.</param>
internal sealed record FieldUsage(string File, string Name, int Values, int Overrides, int Line, int Column, string LineText, string? OverrideValue);

/// <summary>The usages of a serialized field.</summary>
/// <param name="Usages">Files with values or overrides of the field, one entry per file and name.</param>
/// <param name="ObjectCount">Objects (components, asset objects) of the scripts.</param>
/// <param name="ObjectsWithoutValue">Objects of the scripts saved before the field existed: they use its default until saved again.</param>
/// <param name="InstanceSearchCut">Whether the search for prefab instances stopped at its file limit.</param>
internal sealed record FieldUsages(IReadOnlyList<FieldUsage> Usages, int ObjectCount, int ObjectsWithoutValue, bool InstanceSearchCut);

/// <summary>A persistent UnityEvent call of a method by name.</summary>
/// <param name="File">The asset with the call.</param>
/// <param name="Line">The 1-based line of <c>m_MethodName</c>.</param>
/// <param name="EventOwner">The hierarchy path of the GameObject (or the name of the asset object) whose event holds the call.</param>
/// <param name="EventField">The serialized event field, for example <c>m_OnClick</c>.</param>
/// <param name="TargetTypeName">The target's <c>m_TargetAssemblyTypeName</c> (<c>Namespace.Type, Assembly</c>), when written.</param>
/// <param name="TargetScriptGuid">The script GUID of the target component when it is in the same file.</param>
/// <param name="TargetPath">The hierarchy path of the target object when it is in the same file.</param>
internal sealed record PersistentCall(string File, int Line, string EventOwner, string? EventField, string? TargetTypeName, string? TargetScriptGuid, string? TargetPath);

/// <summary>
/// The detailed asset queries: reads the Unity YAML files that the index says reference a GUID or a method name and
/// interprets their objects. One instance per query; parsed files are cached for its duration.
/// </summary>
internal sealed class AssetUsageFinder
{
    /// <summary>The most files the search for prefab instances reads.</summary>
    public const int MaxInstanceSearchFiles = 4000;

    // Recursion bound of hierarchy paths; following an object into its source prefab costs a step of 8.
    private const int MaxDepth = 48;

    private readonly UnityAssetIndex _index;
    private readonly ConcurrentDictionary<string, UnityYamlFile?> _files = new(PathComparer.Instance);
    private readonly ConcurrentDictionary<string, Dictionary<long, UnityYamlDocument>> _transformsByGameObject = new(PathComparer.Instance);
    private readonly ConcurrentDictionary<string, long[]> _rootGameObjects = new(PathComparer.Instance);

    public AssetUsageFinder(UnityAssetIndex index)
    {
        _index = index;
    }

    /// <summary>Components and asset objects of the scripts, and optionally the prefab instances that carry them.</summary>
    public async Task<ScriptUsages> FindScriptUsagesAsync(IReadOnlyCollection<string> scriptGuids, bool includeInstances, CancellationToken cancellationToken)
    {
        HashSet<string> guids = Normalize(scriptGuids);
        List<(string Path, int Count)> referencing = ReferencingFiles(guids);
        await LoadAsync(referencing.Select(r => r.Path), cancellationToken).ConfigureAwait(false);

        List<ScriptObject> objects = [];
        List<(string Path, int Count)> other = [];
        HashSet<string> prefabGuids = new(StringComparer.Ordinal);
        Dictionary<(string File, long Id), PrefabInstanceUsage> instances = [];
        foreach ((string path, int count) in referencing)
        {
            UnityYamlFile? file = GetLoaded(path);
            bool found = false;
            foreach (UnityYamlDocument document in file?.Documents ?? [])
            {
                if (document.ScriptGuid is not { } guid || !guids.Contains(guid))
                {
                    continue;
                }

                found = true;
                if (IsPrefab(path) && _index.GetGuid(path) is { } prefabGuid)
                {
                    prefabGuids.Add(prefabGuid);
                }

                if (document.Stripped)
                {
                    // A placeholder for a component that comes with a prefab instance.
                    if (file!.Find(document.PrefabInstance.FileId) is { } instance)
                    {
                        instances.TryAdd((path, instance.FileId), CreateInstanceUsage(file, instance));
                    }

                    continue;
                }

                bool isComponent = !document.GameObject.IsNull;
                string objectPath = isComponent ? GetGameObjectPath(file!, document.GameObject.FileId, 0) : document.Name ?? string.Empty;
                string name = isComponent ? LastSegment(objectPath) : objectPath;
                objects.Add(new ScriptObject(path, document.FileId, name, objectPath, guid, isComponent));
            }

            if (!found)
            {
                other.Add((path, count));
            }
        }

        bool cut = false;
        if (includeInstances)
        {
            cut = await FindInstancesAsync(prefabGuids, instances, cancellationToken).ConfigureAwait(false);
        }

        List<PrefabInstanceUsage> instanceList = [.. instances.Values.OrderBy(i => i.File, StringComparer.Ordinal).ThenBy(i => i.Path, StringComparer.Ordinal)];
        return new ScriptUsages(objects, instanceList, other, prefabGuids, cut);
    }

    /// <summary>Instances of a prefab in the scenes and prefabs that reference it (not through nested prefabs).</summary>
    public async Task<IReadOnlyList<PrefabInstanceUsage>> FindPrefabInstancesAsync(string prefabGuid, CancellationToken cancellationToken)
    {
        string guid = prefabGuid.Trim().ToLowerInvariant();
        List<string> files = [.. _index.FindReferencingFiles(guid).Select(r => r.File).Where(IsUnityYamlPath)];
        await LoadAsync(files, cancellationToken).ConfigureAwait(false);
        List<PrefabInstanceUsage> instances = [];
        foreach (string path in files)
        {
            foreach (UnityYamlDocument document in GetLoaded(path)?.Documents ?? [])
            {
                if (document.ClassId == UnityYamlDocument.PrefabInstanceClass && document.SourcePrefab.Guid == guid)
                {
                    instances.Add(CreateInstanceUsage(GetLoaded(path)!, document));
                }
            }
        }

        return instances;
    }

    /// <summary>
    /// Values and prefab overrides of serialized fields of the scripts. Each name is a serialized name or a path
    /// <c>owner.field</c> for a field of a <c>[Serializable]</c> type stored in the script's field <c>owner</c>.
    /// </summary>
    public async Task<FieldUsages> FindFieldUsagesAsync(IReadOnlyCollection<string> scriptGuids, IReadOnlyList<string> names, CancellationToken cancellationToken)
    {
        HashSet<string> guids = Normalize(scriptGuids);
        ScriptUsages scripts = await FindScriptUsagesAsync(guids, includeInstances: true, cancellationToken).ConfigureAwait(false);
        HashSet<string> candidates = new(PathComparer.Instance);
        candidates.UnionWith(scripts.Objects.Select(o => o.File));
        candidates.UnionWith(scripts.Instances.Select(i => i.File));
        await LoadAsync(candidates, cancellationToken).ConfigureAwait(false);

        string[][] segments = [.. names.Select(n => n.Split('.'))];
        List<FieldUsage> result = [];
        int withoutValue = 0;
        foreach (string path in candidates.Order(StringComparer.Ordinal))
        {
            if (GetLoaded(path) is not { } file)
            {
                continue;
            }

            int[] values = new int[names.Count];
            int[] overrides = new int[names.Count];
            int[] firstLines = [.. names.Select(_ => int.MaxValue)];
            string?[] overrideValues = new string?[names.Count];
            foreach (UnityYamlDocument document in file.Documents)
            {
                if (!document.Stripped && document.ScriptGuid is { } guid && guids.Contains(guid))
                {
                    bool any = false;
                    for (int index = 0; index < names.Count; index++)
                    {
                        int line = FindValueLine(file, document, segments[index]);
                        if (line >= 0)
                        {
                            any = true;
                            values[index]++;
                            firstLines[index] = Math.Min(firstLines[index], line);
                        }
                    }

                    withoutValue += any ? 0 : 1;
                }

                if (document.ClassId != UnityYamlDocument.PrefabInstanceClass)
                {
                    continue;
                }

                foreach (PrefabModification modification in document.Modifications)
                {
                    for (int index = 0; index < names.Count; index++)
                    {
                        if (PropertyPathMatches(modification.PropertyPath, names[index])
                            && await TargetsScriptAsync(modification.Target, guids, scripts.PrefabGuids, cancellationToken).ConfigureAwait(false))
                        {
                            overrides[index]++;
                            firstLines[index] = Math.Min(firstLines[index], modification.Line);
                            overrideValues[index] ??= modification.Value;
                        }
                    }
                }
            }

            for (int index = 0; index < names.Count; index++)
            {
                if (values[index] + overrides[index] > 0)
                {
                    string text = file.GetLine(firstLines[index]).ToString();
                    int column = text.Length - text.TrimStart(' ').Length + 1;
                    result.Add(new FieldUsage(path, names[index], values[index], overrides[index], firstLines[index] + 1, column, text.Trim(), overrideValues[index]));
                }
            }
        }

        return new FieldUsages(result, scripts.Objects.Count, withoutValue, scripts.InstanceSearchCut);
    }

    /// <summary>Persistent UnityEvent calls whose <c>m_MethodName</c> is <paramref name="methodName"/>.</summary>
    public async Task<IReadOnlyList<PersistentCall>> FindPersistentCallsAsync(string methodName, CancellationToken cancellationToken)
    {
        List<(string Path, int Count)> files = _index.Read(store => store.GetFilesWithMethod(methodName)) ?? [];
        await LoadAsync(files.Select(f => f.Path), cancellationToken).ConfigureAwait(false);
        List<PersistentCall> calls = [];
        foreach ((string path, _) in files)
        {
            if (GetLoaded(path) is not { } file)
            {
                continue;
            }

            for (int line = 0; line < file.LineCount; line++)
            {
                ReadOnlySpan<char> text = file.GetLine(line).Trim();
                if (text.StartsWith("m_MethodName:") && UnityYaml.Unquote(text["m_MethodName:".Length..].Trim().ToString()) == methodName)
                {
                    calls.Add(CreateCall(file, line));
                }
            }
        }

        return calls;
    }

    /// <summary>Whether a property path of a modification is the field or lies inside it (<c>a.Array.data[0].b</c> is <c>a.b</c>).</summary>
    internal static bool PropertyPathMatches(string propertyPath, string name)
    {
        string normalized = NormalizePropertyPath(propertyPath);
        return normalized == name || (normalized.Length > name.Length && normalized.StartsWith(name, StringComparison.Ordinal) && normalized[name.Length] == '.');
    }

    private static string NormalizePropertyPath(string propertyPath)
    {
        if (!propertyPath.Contains(".Array.", StringComparison.Ordinal))
        {
            return propertyPath;
        }

        List<string> segments = [];
        string[] parts = propertyPath.Split('.');
        for (int index = 0; index < parts.Length; index++)
        {
            if (parts[index] == "Array" && index + 1 < parts.Length && (parts[index + 1].StartsWith("data[", StringComparison.Ordinal) || parts[index + 1] == "size"))
            {
                index++;
                continue;
            }

            segments.Add(parts[index]);
        }

        return string.Join('.', segments);
    }

    private static HashSet<string> Normalize(IEnumerable<string> guids) =>
        new(guids.Select(g => g.Trim().ToLowerInvariant()), StringComparer.Ordinal);

    private static bool IsPrefab(string path) => path.EndsWith(".prefab", StringComparison.OrdinalIgnoreCase);

    private static string LastSegment(string path) => path[(path.LastIndexOf('/') + 1)..];

    private static string Combine(string parent, string name) => parent.Length == 0 ? name : name.Length == 0 ? parent : parent + "/" + name;

    // The line of the field's value in a script object: a top-level key, or for owner.field the key inside the owner's value.
    private static int FindValueLine(UnityYamlFile file, UnityYamlDocument document, string[] segments)
    {
        for (int line = document.StartLine + 2; line < document.EndLine; line++)
        {
            ReadOnlySpan<char> text = file.GetLine(line);
            if (!IsKeyLine(text, 2, segments[0]))
            {
                continue;
            }

            if (segments.Length == 1)
            {
                return line;
            }

            for (int inner = line + 1; inner < document.EndLine; inner++)
            {
                ReadOnlySpan<char> innerText = file.GetLine(inner);
                int indent = innerText.Length - innerText.TrimStart(' ').Length;
                if (indent < 2 || (indent == 2 && !innerText[2..].StartsWith("- ")))
                {
                    break;
                }

                ReadOnlySpan<char> content = innerText[indent..];
                if (content.StartsWith("- "))
                {
                    content = content[2..];
                }

                if (IsKey(content, segments[^1]))
                {
                    return inner;
                }
            }

            return -1;
        }

        return -1;
    }

    private static bool IsKeyLine(ReadOnlySpan<char> line, int indent, string key) =>
        line.Length > indent && line[..indent].IsWhiteSpace() && line[indent] != ' ' && IsKey(line[indent..], key);

    private static bool IsKey(ReadOnlySpan<char> content, string key) =>
        content.StartsWith(key) && content.Length > key.Length && content[key.Length] == ':'
        && (content.Length == key.Length + 1 || content[key.Length + 1] == ' ');

    private List<(string Path, int Count)> ReferencingFiles(IEnumerable<string> guids)
    {
        Dictionary<string, int> files = new(PathComparer.Instance);
        foreach (string guid in guids)
        {
            foreach (AssetReference reference in _index.FindReferencingFiles(guid))
            {
                files[reference.File] = files.GetValueOrDefault(reference.File) + reference.Count;
            }
        }

        return [.. files.Select(p => (p.Key, p.Value)).OrderBy(p => p.Key, StringComparer.Ordinal)];
    }

    // Breadth-first over prefabs that hold the script: every PrefabInstance of one of them is a usage, and a prefab that
    // instantiates one (a nested prefab or a variant) holds the script too.
    private async Task<bool> FindInstancesAsync(HashSet<string> prefabGuids, Dictionary<(string File, long Id), PrefabInstanceUsage> instances, CancellationToken cancellationToken)
    {
        Queue<string> queue = new(prefabGuids);
        HashSet<string> read = new(PathComparer.Instance);
        while (queue.Count > 0)
        {
            string prefabGuid = queue.Dequeue();
            List<string> files = [.. _index.FindReferencingFiles(prefabGuid).Select(r => r.File).Where(IsUnityYamlPath)];
            if (read.Count + files.Count > MaxInstanceSearchFiles)
            {
                return true;
            }

            read.UnionWith(files);
            await LoadAsync(files, cancellationToken).ConfigureAwait(false);
            foreach (string path in files)
            {
                if (GetLoaded(path) is not { } file)
                {
                    continue;
                }

                bool hasInstance = false;
                foreach (UnityYamlDocument document in file.Documents)
                {
                    if (document.ClassId == UnityYamlDocument.PrefabInstanceClass && document.SourcePrefab.Guid == prefabGuid)
                    {
                        hasInstance = true;
                        instances.TryAdd((path, document.FileId), CreateInstanceUsage(file, document));
                    }
                }

                if (hasInstance && IsPrefab(path) && _index.GetGuid(path) is { } guid && prefabGuids.Add(guid))
                {
                    queue.Enqueue(guid);
                }
            }
        }

        return false;
    }

    private static bool IsUnityYamlPath(string path) =>
        !path.EndsWith(".meta", StringComparison.OrdinalIgnoreCase) && AssetFileTypes.GetKind(path) == AssetFileKind.Yaml;

    private async Task<bool> TargetsScriptAsync(ObjectReference target, HashSet<string> scriptGuids, IReadOnlySet<string> prefabGuids, CancellationToken cancellationToken)
    {
        if (target.Guid is not { } guid || !prefabGuids.Contains(guid))
        {
            return false;
        }

        if (_index.GetPath(guid) is not { } sourcePath)
        {
            return true;
        }

        await LoadAsync([sourcePath], cancellationToken).ConfigureAwait(false);
        UnityYamlDocument? source = GetLoaded(sourcePath)?.Find(target.FileId);

        // Objects of nested prefabs have computed ids that are not in the source file: the script cannot be checked there.
        return source is null || (source.ClassId == UnityYamlDocument.MonoBehaviourClass && source.ScriptGuid is { } script && scriptGuids.Contains(script));
    }

    private PrefabInstanceUsage CreateInstanceUsage(UnityYamlFile file, UnityYamlDocument instance)
    {
        string source = instance.SourcePrefab.Guid is { } guid ? _index.GetPath(guid) ?? guid : "?";
        bool variant = IsPrefab(file.Path) && instance.TransformParent.IsNull;
        return new PrefabInstanceUsage(file.Path, instance.FileId, GetInstancePath(file, instance, 0), source, variant);
    }

    private PersistentCall CreateCall(UnityYamlFile file, int methodLine)
    {
        UnityYamlDocument? owner = FindDocument(file, methodLine);
        string ownerPath = owner is null ? string.Empty
            : owner.GameObject.IsNull ? owner.Name ?? string.Empty
            : GetGameObjectPath(file, owner.GameObject.FileId, 0);

        // The call item: "- m_Target: {…}" a few lines above, then m_TargetAssemblyTypeName.
        int itemIndent = Indent(file.GetLine(methodLine));
        ObjectReference target = default;
        string? typeName = null;
        int start = owner?.StartLine ?? 0;
        for (int line = methodLine - 1; line > start; line--)
        {
            ReadOnlySpan<char> text = file.GetLine(line);
            ReadOnlySpan<char> content = text.TrimStart(' ');
            if (content.StartsWith("m_TargetAssemblyTypeName:"))
            {
                typeName = content["m_TargetAssemblyTypeName:".Length..].Trim().ToString();
            }

            if (content.StartsWith("- m_Target:") || content.StartsWith("m_Target:"))
            {
                target = UnityYaml.ParseObjectReference(content[(content.IndexOf(':') + 1)..].Trim());
                if (content[0] == '-')
                {
                    break;
                }
            }

            if (Indent(text) < itemIndent - 2)
            {
                break;
            }
        }

        string? eventField = FindEventField(file, methodLine, start);
        string? targetGuid = null;
        string? targetPath = null;
        if (target.Guid is null && file.Find(target.FileId) is { } targetDocument)
        {
            targetGuid = targetDocument.ScriptGuid;
            targetPath = targetDocument.ClassId == UnityYamlDocument.GameObjectClass
                ? GetGameObjectPath(file, targetDocument.FileId, 0)
                : targetDocument.Stripped && file.Find(targetDocument.PrefabInstance.FileId) is { } instance
                    ? GetInstancePath(file, instance, 0)
                    : targetDocument.GameObject.IsNull ? targetDocument.Name : GetGameObjectPath(file, targetDocument.GameObject.FileId, 0);
        }

        return new PersistentCall(file.Path, methodLine + 1, ownerPath, eventField, string.IsNullOrEmpty(typeName) ? null : typeName, targetGuid, targetPath);
    }

    // m_PersistentCalls sits under the event field: "onClick:\n    m_PersistentCalls:\n      m_Calls:".
    private static string? FindEventField(UnityYamlFile file, int methodLine, int start)
    {
        int persistentIndent = -1;
        for (int line = methodLine - 1; line > start; line--)
        {
            ReadOnlySpan<char> text = file.GetLine(line);
            ReadOnlySpan<char> content = text.TrimStart(' ');
            int indent = text.Length - content.Length;
            if (persistentIndent < 0)
            {
                if (content.StartsWith("m_PersistentCalls:"))
                {
                    persistentIndent = indent;
                }

                continue;
            }

            if (indent < persistentIndent && content.Length > 0)
            {
                if (content.StartsWith("- "))
                {
                    content = content[2..];
                }

                int colon = content.IndexOf(':');
                return colon > 0 ? content[..colon].ToString() : null;
            }
        }

        return null;
    }

    private static int Indent(ReadOnlySpan<char> line) => line.Length - line.TrimStart(' ').Length;

    private static UnityYamlDocument? FindDocument(UnityYamlFile file, int line)
    {
        IReadOnlyList<UnityYamlDocument> documents = file.Documents;
        int low = 0;
        int high = documents.Count - 1;
        UnityYamlDocument? found = null;
        while (low <= high)
        {
            int middle = (low + high) / 2;
            if (documents[middle].StartLine <= line)
            {
                found = documents[middle];
                low = middle + 1;
            }
            else
            {
                high = middle - 1;
            }
        }

        return found;
    }

    private string GetGameObjectPath(UnityYamlFile file, long gameObjectId, int depth)
    {
        if (depth > MaxDepth || file.Find(gameObjectId) is not { } gameObject)
        {
            return string.Empty;
        }

        if (gameObject.Stripped)
        {
            return GetStrippedPath(file, gameObject, depth);
        }

        return GetTransformsByGameObject(file).TryGetValue(gameObjectId, out UnityYamlDocument? transform)
            ? GetTransformPath(file, transform.FileId, depth + 1)
            : gameObject.Name ?? string.Empty;
    }

    private string GetTransformPath(UnityYamlFile file, long transformId, int depth)
    {
        if (depth > MaxDepth || file.Find(transformId) is not { } transform)
        {
            return string.Empty;
        }

        if (transform.Stripped)
        {
            return GetStrippedPath(file, transform, depth);
        }

        string name = file.Find(transform.GameObject.FileId)?.Name ?? string.Empty;
        return Combine(GetTransformPath(file, transform.Father.FileId, depth + 1), name);
    }

    // A stripped GameObject or Transform stands for an object of a prefab instance: its path is the instance's path plus
    // the object's path inside the source prefab (whose root is the instance itself).
    private string GetStrippedPath(UnityYamlFile file, UnityYamlDocument stripped, int depth)
    {
        if (file.Find(stripped.PrefabInstance.FileId) is not { } instance)
        {
            return string.Empty;
        }

        string instancePath = GetInstancePath(file, instance, depth + 1);
        string? inner = GetPathInSource(stripped.CorrespondingSource, depth + 1);
        int slash = inner?.IndexOf('/') ?? -1;
        return slash < 0 ? instancePath : Combine(instancePath, inner![(slash + 1)..]);
    }

    private string? GetPathInSource(ObjectReference source, int depth)
    {
        if (depth > MaxDepth || source.Guid is not { } guid || _index.GetPath(guid) is not { } path)
        {
            return null;
        }

        UnityYamlFile? file = Load(path);
        if (file?.Find(source.FileId) is not { } document)
        {
            return null;
        }

        return document.ClassId == UnityYamlDocument.GameObjectClass ? GetGameObjectPath(file, document.FileId, depth + 8)
            : document.IsTransform ? GetTransformPath(file, document.FileId, depth + 8)
            : null;
    }

    // An instance is named by the m_Name override of its source's root GameObject; other m_Name overrides rename children.
    private string GetInstancePath(UnityYamlFile file, UnityYamlDocument instance, int depth)
    {
        string? sourceGuid = instance.SourcePrefab.Guid;
        string? source = sourceGuid is null ? null : _index.GetPath(sourceGuid);
        long[] roots = source is null ? [] : GetRootGameObjectIds(source, depth + 1);
        List<PrefabModification> names = [.. instance.Modifications.Where(m => m.PropertyPath == "m_Name")];
        string? name = roots.Length > 0
            ? names.FirstOrDefault(m => roots.Contains(m.Target.FileId) && (m.Target.Guid is null || m.Target.Guid == sourceGuid))?.Value
            : names.Count == 1 ? names[0].Value : null;
        name ??= source is not null ? Path.GetFileNameWithoutExtension(source) : "?";
        return Combine(GetTransformPath(file, instance.TransformParent.FileId, depth + 1), name);
    }

    /// <summary>
    /// The file ids of the root GameObject of a prefab: the GameObject of the transform without a parent, or for a variant,
    /// the ids its root has as an object of the base prefab's instance (<c>(instance ^ source) &amp; long.MaxValue</c>, or
    /// a stripped placeholder of it). Empty when unknown.
    /// </summary>
    private long[] GetRootGameObjectIds(string path, int depth)
    {
        if (_rootGameObjects.TryGetValue(path, out long[]? cached))
        {
            return cached;
        }

        if (depth > MaxDepth || Load(path) is not { } file)
        {
            return [];
        }

        long[] roots = [];
        if (file.Documents.FirstOrDefault(d => d.IsTransform && !d.Stripped && d.Father.IsNull && !d.GameObject.IsNull) is { } rootTransform)
        {
            roots = [rootTransform.GameObject.FileId];
        }
        else if (file.Documents.FirstOrDefault(d => d.ClassId == UnityYamlDocument.PrefabInstanceClass && d.TransformParent.IsNull) is { SourcePrefab.Guid: { } baseGuid } baseInstance
            && _index.GetPath(baseGuid) is { } basePath)
        {
            List<long> ids = [];
            foreach (long baseRoot in GetRootGameObjectIds(basePath, depth + 1))
            {
                ids.Add((baseInstance.FileId ^ baseRoot) & long.MaxValue);
                ids.AddRange(file.Documents
                    .Where(d => d.Stripped && d.ClassId == UnityYamlDocument.GameObjectClass && d.PrefabInstance.FileId == baseInstance.FileId && d.CorrespondingSource.FileId == baseRoot)
                    .Select(d => d.FileId));
            }

            roots = [.. ids.Distinct()];
        }

        return _rootGameObjects.GetOrAdd(path, roots);
    }

    private Dictionary<long, UnityYamlDocument> GetTransformsByGameObject(UnityYamlFile file) =>
        _transformsByGameObject.GetOrAdd(file.Path, _ =>
        {
            Dictionary<long, UnityYamlDocument> map = [];
            foreach (UnityYamlDocument document in file.Documents)
            {
                if (document.IsTransform && !document.GameObject.IsNull)
                {
                    map.TryAdd(document.GameObject.FileId, document);
                }
            }

            return map;
        });

    private UnityYamlFile? GetLoaded(string path) => _files.TryGetValue(path, out UnityYamlFile? file) ? file : Load(path);

    private async Task LoadAsync(IEnumerable<string> paths, CancellationToken cancellationToken)
    {
        string[] missing = [.. paths.Where(p => !_files.ContainsKey(p) && IsUnityYamlPath(p)).Distinct(PathComparer.Instance)];
        if (missing.Length == 0)
        {
            return;
        }

        await Parallel.ForEachAsync(missing, cancellationToken, (path, _) =>
        {
            Load(path);
            return ValueTask.CompletedTask;
        }).ConfigureAwait(false);
    }

    private UnityYamlFile? Load(string path) =>
        _files.GetOrAdd(path, relative =>
        {
            if (!IsUnityYamlPath(relative))
            {
                return null;
            }

            try
            {
                string text = SharedFiles.ReadAllText(_index.Session.ToAbsolutePath(relative));
                return text.StartsWith("%YAML", StringComparison.Ordinal) ? UnityYamlFile.Parse(relative, text) : null;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                return null;
            }
        });
}
