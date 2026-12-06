using Microsoft.CodeAnalysis;
using Unilens.Features.Assets;
using Unilens.Projects;
using Unilens.Symbols;
using Unilens.Tests.Infrastructure;
using Unilens.Workspace;

namespace Unilens.Tests.Features.Assets;

/// <summary>A loaded fixture with a built asset index and the asset services around it.</summary>
internal sealed class AssetIndexHarness : IAsyncDisposable
{
    public const string AssetsFixture = "AssetsProject";

    private readonly CancellationTokenSource _stopping = new();
    private Task _run = Task.CompletedTask;

    private AssetIndexHarness(FixtureProject fixture)
    {
        Fixture = fixture;
    }

    public FixtureProject Fixture { get; }

    public ProjectSession Session { get; private set; } = null!;

    public UnityAssetIndex Index { get; private set; } = null!;

    public Solution Solution => Session.CurrentSolution;

    public SymbolResolver Resolver => new(Session);

    public SerializedFieldService Fields => new(Session, Resolver, Index);

    public AssetReferenceService References => new(Session, Resolver, Index, Fields);

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    /// <summary>
    /// Loads the fixture, starts the index's background task and waits until it is ready. <paramref name="prepare"/> changes
    /// the copy before the load.
    /// </summary>
    public static async Task<AssetIndexHarness> CreateAsync(
        string fixture = AssetsFixture, UnilensConfiguration? configuration = null, bool watchFiles = false, Action<FixtureProject>? prepare = null)
    {
        AssetIndexHarness harness = new(FixtureProject.Create(fixture));
        prepare?.Invoke(harness.Fixture);
        harness.Session = await harness.Fixture.LoadAsync(configuration, watchFiles);
        harness.Index = new UnityAssetIndex(harness.Session);
        harness._run = harness.Index.RunAsync(harness._stopping.Token);
        if (harness.Index.State != Unilens.Assets.AssetIndexState.Disabled)
        {
            Assert.True(await harness.Index.WaitUntilReadyAsync(TimeSpan.FromMinutes(1), Token), harness.Index.StatusText);
        }

        return harness;
    }

    public Task<string> FindAsync(string target, bool uses = false, int limit = 100) =>
        References.FindAsync(Solution, target, null, uses, limit, Token);

    public Task<string> FindFieldAsync(string symbol, int limit = 50) =>
        Fields.FindAsync(Solution, SymbolQuery.ByName(symbol), limit, Token);

    /// <summary>Tells the index about a change as the watcher would.</summary>
    public void Notify(FileChangeKind kind, string relativePath, string? oldRelativePath = null) =>
        Index.OnFileChanged(new FileChange(kind, Fixture.GetPath(relativePath), oldRelativePath is null ? null : Fixture.GetPath(oldRelativePath)));

    public async ValueTask DisposeAsync()
    {
        await _stopping.CancelAsync();
        await _run;
        Index.Dispose();
        _stopping.Dispose();
        Fixture.Dispose();
    }
}
