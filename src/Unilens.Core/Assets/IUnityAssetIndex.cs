namespace Unilens.Assets;

/// <summary>The state of the Unity asset index.</summary>
public enum AssetIndexState
{
    /// <summary>No asset index is available in this build.</summary>
    Unavailable,

    /// <summary>Turned off by <c>unilens.json</c> (<c>assets.enabled = false</c>).</summary>
    Disabled,

    /// <summary>Waiting for the workspace or scanning assets.</summary>
    Building,

    /// <summary>Built and kept current by the file watcher.</summary>
    Ready,

    /// <summary>The build failed; <see cref="IUnityAssetIndex.StatusText"/> says why.</summary>
    Failed,
}

/// <summary>A file that references a GUID, with the number of references in it.</summary>
/// <param name="File">Asset path relative to the project root, forward slashes.</param>
/// <param name="Count">How many times the GUID occurs in the file.</param>
public sealed record AssetReference(string File, int Count);

/// <summary>A component (a <c>MonoBehaviour</c> of a script) in a scene or prefab.</summary>
/// <param name="File">Scene or prefab path relative to the project root, forward slashes.</param>
/// <param name="GameObjectName">The <c>m_Name</c> of the GameObject the component is on (empty when unknown).</param>
/// <param name="ComponentFileId">The local file id of the component block (<c>--- !u!114 &amp;fileId</c>).</param>
public sealed record ComponentUsage(string File, string GameObjectName, long ComponentFileId);

/// <summary>An asset that stores data for a serialized field of a script.</summary>
/// <param name="File">Asset path relative to the project root, forward slashes.</param>
/// <param name="Count">How many serialized values of the field the file holds.</param>
/// <param name="InPrefabOverrides">True when prefab instance overrides in the file name the field in a <c>propertyPath</c>.</param>
public sealed record SerializedFieldUsage(string File, int Count, bool InPrefabOverrides);

/// <summary>A persistent UnityEvent call (<c>m_PersistentCalls</c>) that calls a method by name.</summary>
/// <param name="File">Asset path relative to the project root, forward slashes.</param>
/// <param name="TargetScriptGuid">The script GUID of the call's target object when it can be determined, otherwise <c>null</c>.</param>
public sealed record PersistentCallUsage(string File, string? TargetScriptGuid);

/// <summary>
/// An asset whose AnimationEvents call a function by name (<c>functionName</c>): an animation clip, or the import settings of
/// a model with clips. Unity calls the function on every <c>MonoBehaviour</c> of the animated GameObject that has a method
/// of that name, whatever its access; the data names no type.
/// </summary>
/// <param name="File">Asset path relative to the project root, forward slashes.</param>
/// <param name="Count">How many AnimationEvents in the file call the function.</param>
public sealed record AnimationEventUsage(string File, int Count);

/// <summary>An asset that stores <c>[SerializeReference]</c> instances of a type.</summary>
/// <param name="File">Asset path relative to the project root, forward slashes.</param>
/// <param name="Count">How many managed reference records of the type the file holds.</param>
public sealed record SerializeReferenceUsage(string File, int Count);

/// <summary>
/// The Unity asset index: GUIDs of <c>.meta</c> files and references between text-serialized assets. The core
/// registers <see cref="NullUnityAssetIndex"/>; the assets feature registers the real index through its
/// <see cref="Modules.IUnilensModule"/>. Paths in and out are relative to the project root (absolute ones are accepted).
/// </summary>
public interface IUnityAssetIndex
{
    /// <summary>The current state.</summary>
    AssetIndexState State { get; }

    /// <summary>One line for <c>workspace_status</c>: state, counts, progress or the reason it is unavailable.</summary>
    string StatusText { get; }

    /// <summary>
    /// Applies the file changes the watcher has queued, as every query does first, so <see cref="StatusText"/> counts the
    /// files as they are now. An index that does not queue changes does nothing.
    /// </summary>
    void ApplyPendingChanges()
    {
    }

    /// <summary>Waits until the index is <see cref="AssetIndexState.Ready"/>; false on timeout or when it cannot become ready.</summary>
    Task<bool> WaitUntilReadyAsync(TimeSpan timeout, CancellationToken cancellationToken);

    /// <summary>The GUID of an asset from its <c>.meta</c>, or <c>null</c>.</summary>
    string? GetGuid(string assetPath);

    /// <summary>The asset path of a GUID, or <c>null</c>.</summary>
    string? GetPath(string guid);

    /// <summary>Text-serialized files that reference <paramref name="guid"/>, with counts.</summary>
    IReadOnlyList<AssetReference> FindReferencingFiles(string guid);

    /// <summary>Components of the script with <paramref name="scriptGuid"/> in scenes and prefabs.</summary>
    Task<IReadOnlyList<ComponentUsage>> FindComponentUsagesAsync(string scriptGuid, CancellationToken cancellationToken);

    /// <summary>
    /// Assets holding data for the serialized field <paramref name="serializedName"/> (as returned by
    /// <c>UnitySymbols.GetSerializedName</c>) of the script with <paramref name="scriptGuid"/>.
    /// </summary>
    Task<IReadOnlyList<SerializedFieldUsage>> FindSerializedFieldUsagesAsync(string scriptGuid, string serializedName, CancellationToken cancellationToken);

    /// <summary>Persistent UnityEvent calls whose <c>m_MethodName</c> is <paramref name="methodName"/>.</summary>
    Task<IReadOnlyList<PersistentCallUsage>> FindPersistentCallsAsync(string methodName, CancellationToken cancellationToken);

    /// <summary>Assets whose AnimationEvents call <paramref name="functionName"/> by name, sorted by path.</summary>
    Task<IReadOnlyList<AnimationEventUsage>> FindAnimationEventsAsync(string functionName, CancellationToken cancellationToken);

    /// <summary>
    /// Assets with <c>[SerializeReference]</c> records of the type <c>{class: className, ns: ns, asm: assembly}</c>.
    /// <paramref name="className"/> is the metadata name of the class (nested classes as <c>Outer/Inner</c>).
    /// </summary>
    Task<IReadOnlyList<SerializeReferenceUsage>> FindSerializeReferenceUsagesAsync(string className, string? ns, string assembly, CancellationToken cancellationToken);
}
