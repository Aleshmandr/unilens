using Unilens.Assets;

namespace Unilens.Tests.Features.Refactoring;

/// <summary>An asset index with canned answers, for the Unity rules of refactorings.</summary>
public sealed class FakeUnityAssetIndex : IUnityAssetIndex
{
    public AssetIndexState State { get; set; } = AssetIndexState.Ready;

    public string StatusText => State.ToString().ToLowerInvariant();

    /// <summary>Files referencing a GUID.</summary>
    public Dictionary<string, List<AssetReference>> References { get; } = [];

    /// <summary>Components by script GUID.</summary>
    public Dictionary<string, List<ComponentUsage>> Components { get; } = [];

    /// <summary>Field data by (script GUID, serialized name).</summary>
    public Dictionary<(string Guid, string Name), List<SerializedFieldUsage>> FieldData { get; } = [];

    /// <summary>Persistent calls by method name.</summary>
    public Dictionary<string, List<PersistentCallUsage>> Calls { get; } = [];

    /// <summary>AnimationEvent calls by function name.</summary>
    public Dictionary<string, List<AnimationEventUsage>> AnimationEvents { get; } = [];

    /// <summary>[SerializeReference] records by (class, namespace, assembly).</summary>
    public Dictionary<(string Class, string? Namespace, string Assembly), List<SerializeReferenceUsage>> SerializeReferences { get; } = [];

    public Task<bool> WaitUntilReadyAsync(TimeSpan timeout, CancellationToken cancellationToken) => Task.FromResult(State == AssetIndexState.Ready);

    public string? GetGuid(string assetPath) => null;

    public string? GetPath(string guid) => null;

    public IReadOnlyList<AssetReference> FindReferencingFiles(string guid) => References.GetValueOrDefault(guid) ?? [];

    public Task<IReadOnlyList<ComponentUsage>> FindComponentUsagesAsync(string scriptGuid, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<ComponentUsage>>(Components.GetValueOrDefault(scriptGuid) ?? []);

    public Task<IReadOnlyList<SerializedFieldUsage>> FindSerializedFieldUsagesAsync(string scriptGuid, string serializedName, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<SerializedFieldUsage>>(FieldData.GetValueOrDefault((scriptGuid, serializedName)) ?? []);

    public Task<IReadOnlyList<PersistentCallUsage>> FindPersistentCallsAsync(string methodName, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<PersistentCallUsage>>(Calls.GetValueOrDefault(methodName) ?? []);

    public Task<IReadOnlyList<AnimationEventUsage>> FindAnimationEventsAsync(string functionName, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<AnimationEventUsage>>(AnimationEvents.GetValueOrDefault(functionName) ?? []);

    public Task<IReadOnlyList<SerializeReferenceUsage>> FindSerializeReferenceUsagesAsync(string className, string? ns, string assembly, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<SerializeReferenceUsage>>(SerializeReferences.GetValueOrDefault((className, ns, assembly)) ?? []);
}
