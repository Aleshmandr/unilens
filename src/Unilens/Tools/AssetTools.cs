using System.ComponentModel;
using ModelContextProtocol.Server;
using Unilens.Features.Assets;
using Unilens.Symbols;
using Unilens.Workspace;

namespace Unilens.Tools;

/// <summary>Unity asset tools: which scenes, prefabs and assets use a script, an asset, a method or a serialized field.</summary>
[McpServerToolType]
internal sealed class AssetTools
{
    private readonly ProjectSession _session;
    private readonly AssetReferenceService _references;
    private readonly SerializedFieldService _fields;

    public AssetTools(ProjectSession session, AssetReferenceService references, SerializedFieldService fields)
    {
        _session = session;
        _references = references;
        _fields = fields;
    }

    [McpServerTool(Name = "find_asset_references", ReadOnly = true, Idempotent = true)]
    [Description("Finds which scenes, prefabs and assets use a Unity script or asset, from the project's text-serialized files " +
        "(Unity need not run). Use it before renaming, moving or deleting a MonoBehaviour, ScriptableObject or asset, or to learn " +
        "where a component sits. For a script it lists its components with the GameObject path (Canvas/Panel/Button) and file id, " +
        "ScriptableObject assets, and prefab instances that bring it through nested prefabs or variants; for an asset, the files " +
        "referencing it with counts (and the instances of a prefab); for a method, the persistent UnityEvent calls (m_MethodName) " +
        "that target its type; for a [Serializable] class, its [SerializeReference] records; for a field, its serialized values. " +
        "direction='uses' lists what an asset refers to instead. Address the target as an asset path (Assets/UI/Shop.prefab, " +
        "Assets/Scripts/Player.cs), a GUID, a type or member name (Player, Game.Player, Player.Heal) or a documentation id " +
        "(T:Game.Player); or give file + line (+ name or column) of a declaration instead of target.")]
    public async Task<string> FindAssetReferences(
        [Description("Asset path relative to the project root, 32-character GUID, type or member name, or documentation id.")] string? target = null,
        [Description("'usedBy' (default): what uses the target. 'uses': what the asset refers to.")] string direction = "usedBy",
        [Description("Instead of target: a C# file (relative or absolute) with the declaration.")] string? file = null,
        [Description("1-based line in file.")] int? line = null,
        [Description("1-based column in line.")] int? column = null,
        [Description("Identifier on line, instead of column.")] string? name = null,
        [Description("Most entries listed per section (default 100; 0 for all).")] int limit = 100,
        CancellationToken cancellationToken = default)
    {
        // Assets answer by path or GUID without C#; a symbol target needs code, which the service checks.
        ReadySolution ready = await ToolSupport.PrepareAsync(_session, [file], cancellationToken, requireCode: false).ConfigureAwait(false);
        if (!ready.IsReady)
        {
            return ready.NotReadyMessage!;
        }

        bool uses;
        switch (direction.Trim().ToLowerInvariant())
        {
            case "usedby" or "used_by" or "used-by" or "":
                uses = false;
                break;
            case "uses":
                uses = true;
                break;
            default:
                return $"Unknown direction '{direction}': use 'usedBy' (what uses the target) or 'uses' (what the asset refers to).";
        }

        SymbolQuery? query = null;
        if (string.IsNullOrWhiteSpace(target))
        {
            if (file is null || line is null)
            {
                return "Give target (an asset path, a GUID or a symbol name), or file and line of a declaration.";
            }

            query = new SymbolQuery(File: file, Line: line, Column: column, Name: name);
        }

        return await _references.FindAsync(ready.Solution!, target, query, uses, limit, cancellationToken).ConfigureAwait(false);
    }

    [McpServerTool(Name = "find_serialized_field_usages", ReadOnly = true, Idempotent = true)]
    [Description("Finds the scenes, prefabs and assets that store a value of a serialized field, and prefab instances that " +
        "override it (m_Modifications propertyPath), with the line of each. Use it before renaming, retyping or removing a field " +
        "of a MonoBehaviour, ScriptableObject or [Serializable] class: data in assets is lost unless the rename keeps it with " +
        "[FormerlySerializedAs]. Reports Unity's facts too: the serialized key (<Name>k__BackingField for [field: SerializeField] " +
        "properties), [FormerlySerializedAs] names (searched too), [SerializeReference], or why the field is not serialized. " +
        "Fields of subclasses' components count; a field of a [Serializable] class is followed into the scripts that hold it. " +
        "Address the field by name (health, Player.health, Game.Player.health), documentation id (F:Game.Player.health), or " +
        "file + line (+ name or column).")]
    public async Task<string> FindSerializedFieldUsages(
        [Description("Field or property: name, Type.Member, or documentation id.")] string? symbol = null,
        [Description("Instead of symbol: a C# file (relative or absolute) with the declaration.")] string? file = null,
        [Description("1-based line in file.")] int? line = null,
        [Description("1-based column in line.")] int? column = null,
        [Description("Identifier on line, instead of column.")] string? name = null,
        [Description("Most files listed (default 50; 0 for all).")] int limit = 50,
        CancellationToken cancellationToken = default)
    {
        ReadySolution ready = await ToolSupport.PrepareAsync(_session, [file], cancellationToken).ConfigureAwait(false);
        if (!ready.IsReady)
        {
            return ready.NotReadyMessage!;
        }

        if (string.IsNullOrWhiteSpace(symbol) && (file is null || line is null))
        {
            return "Give symbol (a field name such as Player.health), or file and line of the field.";
        }

        SymbolQuery query = string.IsNullOrWhiteSpace(symbol)
            ? new SymbolQuery(File: file, Line: line, Column: column, Name: name)
            : new SymbolQuery(Symbol: symbol.Trim());
        return await _fields.FindAsync(ready.Solution!, query, limit, cancellationToken).ConfigureAwait(false);
    }
}
