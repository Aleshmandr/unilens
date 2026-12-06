namespace Unilens.Assets;

/// <summary>The asset index used when no assets module registers a real one: it is unavailable and finds nothing.</summary>
public sealed class NullUnityAssetIndex : IUnityAssetIndex
{
    public AssetIndexState State => AssetIndexState.Unavailable;

    public string StatusText => "unavailable (no asset index in this build)";

    public Task<bool> WaitUntilReadyAsync(TimeSpan timeout, CancellationToken cancellationToken) => Task.FromResult(false);

    public string? GetGuid(string assetPath) => null;

    public string? GetPath(string guid) => null;

    public IReadOnlyList<AssetReference> FindReferencingFiles(string guid) => [];

    public Task<IReadOnlyList<ComponentUsage>> FindComponentUsagesAsync(string scriptGuid, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<ComponentUsage>>([]);

    public Task<IReadOnlyList<SerializedFieldUsage>> FindSerializedFieldUsagesAsync(string scriptGuid, string serializedName, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<SerializedFieldUsage>>([]);

    public Task<IReadOnlyList<PersistentCallUsage>> FindPersistentCallsAsync(string methodName, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<PersistentCallUsage>>([]);

    public Task<IReadOnlyList<AnimationEventUsage>> FindAnimationEventsAsync(string functionName, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<AnimationEventUsage>>([]);

    public Task<IReadOnlyList<SerializeReferenceUsage>> FindSerializeReferenceUsagesAsync(string className, string? ns, string assembly, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<SerializeReferenceUsage>>([]);
}
