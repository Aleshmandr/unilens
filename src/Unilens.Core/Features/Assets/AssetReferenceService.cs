using System.Globalization;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.FindSymbols;
using Unilens.Assets;
using Unilens.Output;
using Unilens.Symbols;
using Unilens.Unity;
using Unilens.Workspace;

namespace Unilens.Features.Assets;

/// <summary>
/// The work of <c>find_asset_references</c>: which assets use an asset or a script (components with their GameObjects,
/// prefab instances), what an asset uses, persistent UnityEvent calls of a method and <c>[SerializeReference]</c> records
/// of a type. Returns compact text for an agent.
/// </summary>
public sealed class AssetReferenceService
{
    private const string BuiltinExtraResources = "0000000000000000e000000000000000";
    private const string DefaultResources = "0000000000000000f000000000000000";

    private readonly ProjectSession _session;
    private readonly SymbolResolver _resolver;
    private readonly IUnityAssetIndex _assets;
    private readonly SerializedFieldService _fields;

    public AssetReferenceService(ProjectSession session, SymbolResolver resolver, IUnityAssetIndex assets, SerializedFieldService fields)
    {
        _session = session;
        _resolver = resolver;
        _assets = assets;
        _fields = fields;
    }

    /// <summary>
    /// Answers <c>find_asset_references</c>. <paramref name="target"/> is an asset path, a GUID or a symbol (name or
    /// documentation id); <paramref name="query"/> addresses a symbol by place instead. <paramref name="uses"/> lists
    /// what the asset refers to instead of what refers to it.
    /// </summary>
    public async Task<string> FindAsync(Solution solution, string? target, SymbolQuery? query, bool uses, int limit, CancellationToken cancellationToken)
    {
        if (await AssetIndexWait.GetNotReadyMessageAsync(_assets, cancellationToken).ConfigureAwait(false) is { } notReady)
        {
            return notReady;
        }

        UnityAssetIndex index = (UnityAssetIndex)_assets;
        string text = target?.Trim() ?? string.Empty;
        if (query is null)
        {
            if (text.Length == 0)
            {
                return "Give a target: an asset path (Assets/…), a GUID, or a C# type or method (name or documentation id).";
            }

            if (AssetGuid.TryParse(text, out _) || UnityMetaFiles.IsGuid(text))
            {
                return await DescribeAssetAsync(index, text.ToLowerInvariant(), index.GetPath(text), uses, limit, cancellationToken).ConfigureAwait(false);
            }

            if (LooksLikePath(text))
            {
                return await DescribePathAsync(index, solution, text, uses, limit, cancellationToken).ConfigureAwait(false);
            }

            query = SymbolQuery.ByName(text);
        }

        if (_session.DescribeMissingCode() is { } missingCode)
        {
            return missingCode;
        }

        SymbolResolution resolution = await _resolver.ResolveAsync(solution, query, cancellationToken).ConfigureAwait(false);
        string? note = null;
        if (resolution is SymbolResolution.Ambiguous ambiguous)
        {
            // In an asset query a name usually means the script: pick the only Unity object among the candidates.
            ISymbol[] scripts = [.. ambiguous.Candidates.Where(c => c is INamedTypeSymbol type && UnitySymbols.IsUnityObject(type))];
            if (scripts.Length != 1)
            {
                return _resolver.FormatFailure(resolution);
            }

            note = $"({text} is ambiguous; using the Unity class {SymbolFormat.GetQualifiedName(scripts[0])}. Others: " +
                string.Join(", ", ambiguous.Candidates.Where(c => !SymbolEqualityComparer.Default.Equals(c, scripts[0])).Select(SymbolFormat.GetDocumentationId)) + ")";
            resolution = new SymbolResolution.Found(scripts[0], solution.Projects.First());
        }

        if (resolution is not SymbolResolution.Found found)
        {
            return _resolver.FormatFailure(resolution);
        }

        string result = found.Symbol switch
        {
            INamedTypeSymbol type => await DescribeTypeAsync(index, solution, type, uses, limit, cancellationToken).ConfigureAwait(false),
            IMethodSymbol method => await DescribeMethodAsync(index, solution, method, limit, cancellationToken).ConfigureAwait(false),
            IPropertySymbol property => await DescribePropertyAsync(index, solution, property, limit, cancellationToken).ConfigureAwait(false),
            IFieldSymbol => await _fields.DescribeAsync(solution, found.Symbol, limit, cancellationToken).ConfigureAwait(false),
            _ => $"{SymbolFormat.GetQualifiedName(found.Symbol)} is a {SymbolFormat.GetKind(found.Symbol)}; assets refer to scripts (types), " +
                "call methods through UnityEvents and store fields. Pass a type, a method, a field or an asset.",
        };
        return note is null ? result : note + "\n" + result;
    }

    private static bool LooksLikePath(string text) =>
        text.Contains('/', StringComparison.Ordinal) || text.Contains('\\', StringComparison.Ordinal) || Path.IsPathRooted(text);

    private static string Format(long value) => value.ToString("N0", CultureInfo.InvariantCulture);

    private static string Plural(long count, string singular, string? plural = null) =>
        $"{Format(count)} {(count == 1 ? singular : plural ?? singular + "s")}";

    private static string DescribeKind(string path)
    {
        string extension = Path.GetExtension(path).ToLowerInvariant();
        return extension switch
        {
            ".unity" => "scene",
            ".prefab" => "prefab",
            ".meta" => "import settings",
            _ => "asset",
        };
    }

    private async Task<string> DescribePathAsync(UnityAssetIndex index, Solution solution, string text, bool uses, int limit, CancellationToken cancellationToken)
    {
        string relative = _session.ToRelativePath(text);
        if (relative.EndsWith(".meta", StringComparison.OrdinalIgnoreCase))
        {
            relative = relative[..^".meta".Length];
        }

        string absolute = _session.ToAbsolutePath(relative);
        string? guid = index.GetGuid(relative);
        if (guid is null && !File.Exists(absolute) && !Directory.Exists(absolute))
        {
            return $"No asset at {relative}. Give a path relative to the project root (Assets/…, Packages/…) or a GUID.";
        }

        if (!uses && relative.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) && guid is not null)
        {
            INamedTypeSymbol? type = await FindScriptTypeAsync(solution, absolute, cancellationToken).ConfigureAwait(false);
            if (type is not null)
            {
                return await DescribeTypeAsync(index, solution, type, uses, limit, cancellationToken).ConfigureAwait(false);
            }
        }

        if (guid is null && !uses)
        {
            return $"{relative} has no .meta file, so assets cannot refer to it (Unity creates the .meta when it imports the file).";
        }

        return await DescribeAssetAsync(index, guid, relative, uses, limit, cancellationToken).ConfigureAwait(false);
    }

    // The class a script file declares under its own name, as Unity requires.
    private static async Task<INamedTypeSymbol?> FindScriptTypeAsync(Solution solution, string path, CancellationToken cancellationToken)
    {
        string name = Path.GetFileNameWithoutExtension(path);
        foreach (DocumentId id in solution.GetDocumentIdsWithFilePath(path))
        {
            Document? document = solution.GetDocument(id);
            if (document is null || await document.GetSemanticModelAsync(cancellationToken).ConfigureAwait(false) is not { } model)
            {
                continue;
            }

            if (await document.GetSyntaxRootAsync(cancellationToken).ConfigureAwait(false) is not { } root)
            {
                continue;
            }

            foreach (SyntaxNode node in root.DescendantNodes().OfType<ClassDeclarationSyntax>())
            {
                if (model.GetDeclaredSymbol(node, cancellationToken) is INamedTypeSymbol type && type.Name == name)
                {
                    return type;
                }
            }
        }

        return null;
    }

    private async Task<string> DescribeAssetAsync(UnityAssetIndex index, string? guid, string? path, bool uses, int limit, CancellationToken cancellationToken)
    {
        TextReport report = new(_session);
        string title = path is null ? $"GUID {guid} (no asset in the project has it)" : guid is null ? path : $"{path} (guid {guid})";
        if (uses)
        {
            AppendUses(index, report, title, path, limit);
            return report.ToString();
        }

        IReadOnlyList<AssetReference> files = index.FindReferencingFiles(guid!);
        if (files.Count == 0)
        {
            report.Line($"{title}: no text-serialized asset refers to it.");
            report.Line("Binary assets and references made by code (Resources.Load, Addressables keys, names) are not indexed.");
            return report.ToString();
        }

        int total = files.Sum(f => f.Count);
        report.Line($"{title}: referenced by {Plural(files.Count, "file")}, {Plural(total, "reference")}");
        Dictionary<string, List<PrefabInstanceUsage>> instances = [];
        if (path is not null && path.EndsWith(".prefab", StringComparison.OrdinalIgnoreCase))
        {
            AssetUsageFinder finder = new(index);
            foreach (PrefabInstanceUsage instance in await finder.FindPrefabInstancesAsync(guid!, cancellationToken).ConfigureAwait(false))
            {
                if (!instances.TryGetValue(instance.File, out List<PrefabInstanceUsage>? list))
                {
                    instances[instance.File] = list = [];
                }

                list.Add(instance);
            }
        }

        report.List(files, limit, (r, file) =>
        {
            string line = $"{file.File}  {Plural(file.Count, "reference")}";
            if (file.File.EndsWith(".meta", StringComparison.OrdinalIgnoreCase))
            {
                line += " (import settings)";
            }

            if (instances.TryGetValue(file.File, out List<PrefabInstanceUsage>? list))
            {
                line += list.Count == 1 && list[0].IsVariant
                    ? "; a variant of it"
                    : $"; {Plural(list.Count, "instance")}: " + string.Join(", ", list.Take(5).Select(i => i.Path)) + (list.Count > 5 ? ", …" : string.Empty);
            }

            r.Line(line);
        });
        return report.ToString();
    }

    private static void AppendUses(UnityAssetIndex index, TextReport report, string title, string? path, int limit)
    {
        if (path is null)
        {
            report.Line($"{title}: give an asset path to list what it uses.");
            return;
        }

        IReadOnlyList<GuidCount> own = index.Read(store => store.GetReferences(path)) ?? [];
        IReadOnlyList<GuidCount> meta = index.Read(store => store.GetReferences(path + ".meta")) ?? [];
        if (own.Count == 0 && meta.Count == 0)
        {
            bool scanned = AssetFileTypes.GetKind(path) is AssetFileKind.Yaml or AssetFileKind.Text;
            report.Line(scanned
                ? $"{title} refers to no other asset."
                : $"{title} is not a text-serialized asset (code, media or a binary file), so Unilens does not read what it uses.");
            return;
        }

        report.Line($"{title} uses {Plural(own.Count + meta.Count, "asset")} ({Plural(own.Sum(r => r.Count) + meta.Sum(r => r.Count), "reference")})");
        AppendUsedAssets(index, report, own, limit);
        if (meta.Count > 0)
        {
            report.Line("Import settings (.meta):");
            AppendUsedAssets(index, report, meta, limit);
        }
    }

    private static void AppendUsedAssets(UnityAssetIndex index, TextReport report, IReadOnlyList<GuidCount> references, int limit)
    {
        List<(string Name, int Count)> resolved = [];
        int unknown = 0;
        int unknownCount = 0;
        int builtIn = 0;
        foreach (GuidCount reference in references)
        {
            string guid = reference.Guid.ToString();
            if (guid is BuiltinExtraResources or DefaultResources)
            {
                builtIn += reference.Count;
            }
            else if (index.GetPath(guid) is { } assetPath)
            {
                resolved.Add((assetPath, reference.Count));
            }
            else
            {
                unknown++;
                unknownCount += reference.Count;
            }
        }

        resolved.Sort((a, b) => string.CompareOrdinal(a.Name, b.Name));
        report.List(resolved, limit, (r, asset) => r.Line($"  {asset.Name}  {asset.Count}"));
        if (builtIn > 0)
        {
            report.Line($"  Unity built-in resources  {builtIn}");
        }

        if (unknown > 0)
        {
            report.Line($"  {Plural(unknown, "GUID")} without an asset ({Plural(unknownCount, "reference")}): deleted assets, or IDs that are not asset GUIDs");
        }
    }

    private async Task<string> DescribeTypeAsync(UnityAssetIndex index, Solution solution, INamedTypeSymbol type, bool uses, int limit, CancellationToken cancellationToken)
    {
        UnityScriptLocator locator = new(_session, index);
        string name = SymbolFormat.GetQualifiedName(type);
        if (!UnitySymbols.IsUnityObject(type))
        {
            return await DescribeNonScriptTypeAsync(index, type, limit, cancellationToken).ConfigureAwait(false);
        }

        UnityScript? own = locator.Locate(type, out string? problem);
        if (uses)
        {
            return own is null ? problem! : await DescribeAssetAsync(index, own.Guid, own.Path, uses: true, limit, cancellationToken).ConfigureAwait(false);
        }

        IReadOnlyList<UnityScript> scripts = own is not null && !type.IsAbstract
            ? [own]
            : await locator.LocateWithSubclassesAsync(type, solution, cancellationToken).ConfigureAwait(false);
        if (scripts.Count == 0)
        {
            return problem ?? $"{name} is abstract and no subclass of it is a script, so no asset uses it.";
        }

        AssetUsageFinder finder = new(index);
        ScriptUsages usages = await finder.FindScriptUsagesAsync([.. scripts.Select(s => s.Guid)], includeInstances: true, cancellationToken).ConfigureAwait(false);
        TextReport report = new(_session);
        Dictionary<string, string> scriptNames = scripts.ToDictionary(s => s.Guid, s => s.Type.Name, StringComparer.Ordinal);
        bool several = scripts.Count > 1;
        string subject = several
            ? $"{name} ({(type.IsAbstract ? "abstract" : "with subclasses")}): {Plural(scripts.Count, "script")} " + string.Join(", ", scripts.Take(10).Select(s => s.Type.Name)) + (scripts.Count > 10 ? ", …" : string.Empty)
            : $"{name} is the script {scripts[0].Path} (guid {scripts[0].Guid})";
        report.Line($"{subject}: {Summarize(usages)}");
        AppendObjects(report, usages.Objects.Where(o => o.IsComponent).ToList(), "Components:", several ? scriptNames : null, limit);
        AppendObjects(report, usages.Objects.Where(o => !o.IsComponent).ToList(), "Asset objects:", several ? scriptNames : null, limit);
        if (usages.Instances.Count > 0)
        {
            report.Line("Prefab instances that bring it with their prefab:");
            AppendGrouped(report, usages.Instances, i => i.File, limit, (r, i) => r.Line($"  {i.Path}  &{i.FileId}  {(i.IsVariant ? "variant" : "instance")} of {i.SourcePrefab}"));
        }

        if (usages.InstanceSearchCut)
        {
            report.Line($"(the search for prefab instances stopped after {Format(AssetUsageFinder.MaxInstanceSearchFiles)} files)");
        }

        if (usages.OtherFiles.Count > 0)
        {
            report.Line("Other references to the script (fields holding it, import settings):");
            report.List(usages.OtherFiles, limit, (r, f) => r.Line($"  {f.Path}  {f.Count}"));
        }

        if (!several && !type.IsSealed && !type.IsAbstract)
        {
            IReadOnlyList<UnityScript> all = await locator.LocateWithSubclassesAsync(type, solution, cancellationToken).ConfigureAwait(false);
            if (all.Count > 1)
            {
                report.Line($"Subclasses with their own scripts (ask for them by name): {string.Join(", ", all.Where(s => s.Guid != scripts[0].Guid).Take(10).Select(s => s.Type.Name))}");
            }
        }

        return report.ToString();
    }

    private static string Summarize(ScriptUsages usages)
    {
        List<string> parts = [];
        List<ScriptObject> components = [.. usages.Objects.Where(o => o.IsComponent)];
        if (components.Count > 0)
        {
            parts.Add($"{Plural(components.Count, "component")} in {DescribeFiles(components.Select(c => c.File))}");
        }

        List<ScriptObject> assets = [.. usages.Objects.Where(o => !o.IsComponent)];
        if (assets.Count > 0)
        {
            parts.Add($"{Plural(assets.Count, "asset object")} in {DescribeFiles(assets.Select(c => c.File))}");
        }

        if (usages.Instances.Count > 0)
        {
            parts.Add($"{Plural(usages.Instances.Count, "prefab instance")} in {DescribeFiles(usages.Instances.Select(i => i.File))}");
        }

        if (usages.OtherFiles.Count > 0)
        {
            parts.Add($"{Plural(usages.OtherFiles.Count, "other referencing file")}");
        }

        return parts.Count == 0 ? "no asset uses it" : string.Join("; ", parts);
    }

    private static string DescribeFiles(IEnumerable<string> files)
    {
        List<string> distinct = [.. files.Distinct(PathComparer.Instance)];
        IEnumerable<string> kinds = distinct
            .GroupBy(DescribeKind)
            .OrderBy(g => g.Key, StringComparer.Ordinal)
            .Select(g => Plural(g.Count(), g.Key));
        return string.Join(", ", kinds);
    }

    private static void AppendObjects(TextReport report, List<ScriptObject> objects, string heading, Dictionary<string, string>? scriptNames, int limit)
    {
        if (objects.Count == 0)
        {
            return;
        }

        report.Line(heading);
        AppendGrouped(report, objects, o => o.File, limit, (r, o) =>
        {
            string script = scriptNames is not null && scriptNames.TryGetValue(o.ScriptGuid, out string? scriptName) ? $"  ({scriptName})" : string.Empty;
            r.Line($"  {(o.ObjectPath.Length > 0 ? o.ObjectPath : "(unnamed)")}  &{o.FileId}{script}");
        });
    }

    // Items under a line naming their file; at most limit items in all, then "… and N more in M files".
    private static void AppendGrouped<T>(TextReport report, IReadOnlyList<T> items, Func<T, string> file, int limit, Action<TextReport, T> append)
    {
        int shown = 0;
        foreach (IGrouping<string, T> group in items.GroupBy(file, PathComparer.Instance).OrderBy(g => g.Key, StringComparer.Ordinal))
        {
            if (limit > 0 && shown >= limit)
            {
                break;
            }

            report.Line(group.Key);
            foreach (T item in group)
            {
                if (limit > 0 && shown >= limit)
                {
                    break;
                }

                append(report, item);
                shown++;
            }
        }

        if (limit > 0 && items.Count > shown)
        {
            int files = items.Skip(shown).Select(file).Distinct(PathComparer.Instance).Count();
            report.Line($"{TextReport.MoreLine(items.Count - shown)} in {Plural(files, "file")}");
        }
    }

    private async Task<string> DescribeNonScriptTypeAsync(UnityAssetIndex index, INamedTypeSymbol type, int limit, CancellationToken cancellationToken)
    {
        string name = SymbolFormat.GetQualifiedName(type);
        if (!UnitySymbols.IsSerializableType(type) || type.TypeKind is not (TypeKind.Class or TypeKind.Struct))
        {
            return $"{name} is not a Unity object (MonoBehaviour, ScriptableObject…), so no asset refers to it. Assets refer to scripts by the " +
                "GUID of their file, call methods through UnityEvents and store [Serializable] types inside fields.";
        }

        string className = GetManagedClassName(type);
        string? ns = type.ContainingNamespace is { IsGlobalNamespace: false } containing ? containing.ToDisplayString() : null;
        string assembly = type.ContainingAssembly?.Name ?? string.Empty;
        IReadOnlyList<SerializeReferenceUsage> usages = await index.FindSerializeReferenceUsagesAsync(className, ns, assembly, cancellationToken).ConfigureAwait(false);
        TextReport report = new(_session);
        report.Line($"{name} is [Serializable], not a Unity object: assets store it by value inside the fields that hold it (find_serialized_field_usages " +
            "on those fields finds them), and as [SerializeReference] records {class: " + className + ", ns: " + (ns ?? string.Empty) + ", asm: " + assembly + "}.");
        if (usages.Count == 0)
        {
            report.Line("No asset stores it as a [SerializeReference] record.");
            return report.ToString();
        }

        report.Line($"[SerializeReference] records in {Plural(usages.Count, "file")}, {Plural(usages.Sum(u => u.Count), "record")}:");
        report.List(usages, limit, (r, u) => r.Line($"  {u.File}  {u.Count}"));
        return report.ToString();
    }

    /// <summary>The class name Unity writes in <c>[SerializeReference]</c> records: nested classes as <c>Outer/Inner</c>.</summary>
    internal static string GetManagedClassName(INamedTypeSymbol type)
    {
        string name = type.MetadataName;
        for (INamedTypeSymbol? outer = type.ContainingType; outer is not null; outer = outer.ContainingType)
        {
            name = outer.MetadataName + "/" + name;
        }

        return name;
    }

    private async Task<string> DescribeMethodAsync(UnityAssetIndex index, Solution solution, IMethodSymbol method, int limit, CancellationToken cancellationToken)
    {
        string name = SymbolFormat.GetQualifiedName(method);
        if (method.MethodKind != MethodKind.Ordinary)
        {
            return $"{name} is a {SymbolFormat.GetKind(method)}; UnityEvents call ordinary methods by name only.";
        }

        TextReport report = new(_session);
        string message = UnitySymbols.IsUnityMessage(method) ? $" {method.Name} is also a Unity message, which Unity calls by name." : string.Empty;
        await AppendPersistentCallsAsync(index, solution, report, name, method.Name, method.ContainingType, message, limit, cancellationToken).ConfigureAwait(false);
        if (UnitySymbols.CanReceiveAnimationEvent(method))
        {
            await AppendAnimationEventsAsync(index, report, method.Name, limit, cancellationToken).ConfigureAwait(false);
        }

        return report.ToString();
    }

    // A UnityEvent can call a property's setter by name (m_MethodName: set_Volume).
    private async Task<string> DescribePropertyAsync(UnityAssetIndex index, Solution solution, IPropertySymbol property, int limit, CancellationToken cancellationToken)
    {
        string fields = await _fields.DescribeAsync(solution, property, limit, cancellationToken).ConfigureAwait(false);
        if (UnitySymbols.GetUnityEventSetter(property) is not { } setter)
        {
            return fields;
        }

        TextReport report = new(_session);
        report.Line(fields);
        await AppendPersistentCallsAsync(index, solution, report, $"Its setter {setter.Name}", setter.Name, property.ContainingType, string.Empty, limit, cancellationToken).ConfigureAwait(false);
        return report.ToString();
    }

    private async Task AppendPersistentCallsAsync(
        UnityAssetIndex index, Solution solution, TextReport report, string name, string methodName, INamedTypeSymbol containing, string message, int limit, CancellationToken cancellationToken)
    {
        AssetUsageFinder finder = new(index);
        IReadOnlyList<PersistentCall> calls = await finder.FindPersistentCallsAsync(methodName, cancellationToken).ConfigureAwait(false);
        UnityScriptLocator locator = new(_session, index);
        HashSet<string> scriptGuids = new(StringComparer.Ordinal);
        if (UnitySymbols.IsUnityObject(containing))
        {
            scriptGuids.UnionWith((await locator.LocateWithSubclassesAsync(containing, solution, cancellationToken).ConfigureAwait(false)).Select(s => s.Guid));
        }

        HashSet<string> typeNames = new(StringComparer.Ordinal) { GetFullMetadataName(containing) };
        if (containing.TypeKind == TypeKind.Class && !containing.IsSealed)
        {
            IEnumerable<INamedTypeSymbol> derived = await SymbolFinder.FindDerivedClassesAsync(containing.OriginalDefinition, solution, transitive: true, cancellationToken: cancellationToken).ConfigureAwait(false);
            typeNames.UnionWith(derived.Select(GetFullMetadataName));
        }

        List<(PersistentCall Call, bool Known)> matching = [];
        int otherTypes = 0;
        foreach (PersistentCall call in calls)
        {
            bool? matches = MatchesTarget(call, typeNames, scriptGuids);
            if (matches == false)
            {
                otherTypes++;
            }
            else
            {
                matching.Add((call, matches == true));
            }
        }

        if (matching.Count == 0)
        {
            report.Line($"{name}: no persistent UnityEvent call (m_MethodName: {methodName}) targets {containing.Name}." + message);
            if (otherTypes > 0)
            {
                report.Line($"{Plural(otherTypes, "call")} of a method named {methodName} on other types.");
            }

            return;
        }

        report.Line($"{name}: {Plural(matching.Count, "persistent UnityEvent call")} in {Plural(matching.Select(c => c.Call.File).Distinct(PathComparer.Instance).Count(), "file")}" +
            (otherTypes > 0 ? $" (and {Format(otherTypes)} on other types with a method of that name)" : string.Empty) + "." + message);
        report.List(matching, limit, (r, item) =>
        {
            PersistentCall call = item.Call;
            string owner = call.EventOwner.Length > 0 ? call.EventOwner : "(unnamed)";
            string field = call.EventField is null ? string.Empty : "." + call.EventField;
            string targetText = call.TargetPath is not null ? $" → {call.TargetPath}" : string.Empty;
            r.Location(_session.ToAbsolutePath(call.File), call.Line, 1, $"{owner}{field}{targetText}", item.Known ? null : "target type unknown");
        });
    }

    // AnimationEvents name only a function: Unity calls it on every MonoBehaviour of the animated GameObject that has it.
    private async Task AppendAnimationEventsAsync(UnityAssetIndex index, TextReport report, string functionName, int limit, CancellationToken cancellationToken)
    {
        IReadOnlyList<AnimationEventUsage> files = await index.FindAnimationEventsAsync(functionName, cancellationToken).ConfigureAwait(false);
        if (files.Count == 0)
        {
            report.Line($"No AnimationEvent (functionName: {functionName}) calls a function of that name.");
            return;
        }

        List<(string File, int Line, string Text)> events = [];
        foreach (AnimationEventUsage usage in files)
        {
            events.AddRange(FindAnimationEventLines(usage.File, functionName, cancellationToken));
        }

        report.Line($"{Plural(files.Sum(f => f.Count), "AnimationEvent")} in {Plural(files.Count, "file")} call a function named {functionName} on the animated " +
            "GameObject (matched by name: the clips name no class, so some may be meant for another script with a method of that name):");
        report.List(events, limit, (r, e) => r.Location(_session.ToAbsolutePath(e.File), e.Line, 1, e.Text));
    }

    private IEnumerable<(string File, int Line, string Text)> FindAnimationEventLines(string file, string functionName, CancellationToken cancellationToken)
    {
        List<(string, int, string)> lines = [];
        try
        {
            int number = 0;
            foreach (string line in SharedFiles.ReadLines(_session.ToAbsolutePath(file)))
            {
                cancellationToken.ThrowIfCancellationRequested();
                number++;
                string trimmed = line.Trim();
                if (trimmed.StartsWith("functionName:", StringComparison.Ordinal) && UnityYaml.Unquote(trimmed["functionName:".Length..].Trim()) == functionName)
                {
                    lines.Add((file, number, trimmed));
                }
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Changed since it was indexed; the next query sees the new state.
        }

        return lines;
    }

    // True when the call's target is the method's type or a subclass, false when it is another type, null when unknown.
    private static bool? MatchesTarget(PersistentCall call, HashSet<string> typeNames, HashSet<string> scriptGuids)
    {
        if (call.TargetScriptGuid is { } guid && scriptGuids.Count > 0)
        {
            return scriptGuids.Contains(guid);
        }

        if (call.TargetTypeName is { } typeName)
        {
            return typeNames.Contains(typeName.Split(',')[0].Trim());
        }

        return null;
    }

    // Namespace.Outer+Inner, as Unity writes m_TargetAssemblyTypeName.
    private static string GetFullMetadataName(INamedTypeSymbol type)
    {
        string name = type.MetadataName;
        for (INamedTypeSymbol? outer = type.ContainingType; outer is not null; outer = outer.ContainingType)
        {
            name = outer.MetadataName + "+" + name;
        }

        return type.ContainingNamespace is { IsGlobalNamespace: false } ns ? ns.ToDisplayString() + "." + name : name;
    }
}
