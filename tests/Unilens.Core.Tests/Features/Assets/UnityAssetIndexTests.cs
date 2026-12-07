using Microsoft.Extensions.DependencyInjection;
using Unilens.Assets;
using Unilens.Features.Assets;
using Unilens.Modules;
using Unilens.Projects;
using Unilens.Symbols;
using Unilens.Tests.Infrastructure;
using Unilens.Workspace;

namespace Unilens.Tests.Features.Assets;

public sealed class UnityAssetIndexTests
{
    private const string PlayerScript = "a1b2c3d4e5f60718293a4b5c6d7e8f90";
    private const string WeaponConfigScript = "c3d4e5f60718293a4b5c6d7e8f90a1b2";
    private const string PlayerPrefab = "7e8f90a1b2c3d4e5f60718293a4b5c6d";
    private const string SwordAsset = "90a1b2c3d4e5f60718293a4b5c6d7e8f";

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task MapsGuidsAndPathsOfMetaFiles()
    {
        await using AssetIndexHarness harness = await AssetIndexHarness.CreateAsync(FixtureProject.Basic);
        UnityAssetIndex index = harness.Index;

        Assert.Equal(AssetIndexState.Ready, index.State);
        Assert.StartsWith("ready: ", index.StatusText, StringComparison.Ordinal);
        Assert.Equal(PlayerPrefab, index.GetGuid("Assets/Prefabs/Player.prefab"));
        Assert.Equal(PlayerPrefab, index.GetGuid(harness.Fixture.GetPath("Assets/Prefabs/Player.prefab")));
        Assert.Equal("Assets/Prefabs/Player.prefab", index.GetPath(PlayerPrefab));
        Assert.Equal("Assets/Prefabs/Player.prefab", index.GetPath(PlayerPrefab.ToUpperInvariant()));
        Assert.Equal(SwordAsset, index.GetGuid("Assets/Data/Sword.asset"));
        Assert.Equal(PlayerScript, index.GetGuid("Assets/Scripts/Player.cs"));
        Assert.Null(index.GetGuid("Assets/Nothing.prefab"));
        Assert.Null(index.GetPath("not a guid"));
    }

    [Fact]
    public async Task FindsFilesThatReferenceAGuid()
    {
        await using AssetIndexHarness harness = await AssetIndexHarness.CreateAsync(FixtureProject.Basic);

        Assert.Equal(
            [new AssetReference("Assets/Prefabs/Player.prefab", 1), new AssetReference("Assets/Scenes/Main.unity", 1)],
            harness.Index.FindReferencingFiles(PlayerScript));
        Assert.Equal([new AssetReference("Assets/Scenes/Main.unity", 6)], harness.Index.FindReferencingFiles(PlayerPrefab));
        Assert.Equal([new AssetReference("Assets/Prefabs/Player.prefab", 1)], harness.Index.FindReferencingFiles(SwordAsset));
        Assert.Empty(harness.Index.FindReferencingFiles("ffffffffffffffffffffffffffffffff"));
    }

    [Fact]
    public async Task FindsComponentsOfAScript()
    {
        await using AssetIndexHarness harness = await AssetIndexHarness.CreateAsync(FixtureProject.Basic);

        // The stripped placeholder in Main.unity belongs to the prefab instance, not to a component of the scene.
        Assert.Equal([new ComponentUsage("Assets/Prefabs/Player.prefab", "Player", 11400100000001)], await harness.Index.FindComponentUsagesAsync(PlayerScript, Token));
        Assert.Empty(await harness.Index.FindComponentUsagesAsync(WeaponConfigScript, Token));
    }

    [Fact]
    public async Task FindsValuesAndPrefabOverridesOfASerializedField()
    {
        await using AssetIndexHarness harness = await AssetIndexHarness.CreateAsync(FixtureProject.Basic);
        UnityAssetIndex index = harness.Index;

        Assert.Equal(
            [new SerializedFieldUsage("Assets/Prefabs/Player.prefab", 1, false), new SerializedFieldUsage("Assets/Scenes/Main.unity", 1, true)],
            await index.FindSerializedFieldUsagesAsync(PlayerScript, "speed", Token));
        Assert.Equal(
            [new SerializedFieldUsage("Assets/Prefabs/Player.prefab", 1, false)],
            await index.FindSerializedFieldUsagesAsync(PlayerScript, "<DisplayName>k__BackingField", Token));
        Assert.Equal(
            [new SerializedFieldUsage("Assets/Data/Sword.asset", 1, false)],
            await index.FindSerializedFieldUsagesAsync(WeaponConfigScript, "damage", Token));
        Assert.Empty(await index.FindSerializedFieldUsagesAsync(PlayerScript, "score", Token));
    }

    [Fact]
    public async Task FindsPersistentCallsWithTheirTargetScript()
    {
        await using AssetIndexHarness harness = await AssetIndexHarness.CreateAsync(FixtureProject.Basic);

        Assert.Equal([new PersistentCallUsage("Assets/Scenes/Main.unity", PlayerScript)], await harness.Index.FindPersistentCallsAsync("Heal", Token));
        Assert.Empty(await harness.Index.FindPersistentCallsAsync("TakeDamage", Token));
    }

    [Fact]
    public async Task FindsSerializeReferenceRecords()
    {
        await using AssetIndexHarness harness = await AssetIndexHarness.CreateAsync(FixtureProject.Basic);

        Assert.Equal([new SerializeReferenceUsage("Assets/Prefabs/Player.prefab", 1)], await harness.Index.FindSerializeReferenceUsagesAsync("Dash", "Game", "Assembly-CSharp", Token));
        Assert.Empty(await harness.Index.FindSerializeReferenceUsagesAsync("Shield", "Game", "Assembly-CSharp", Token));
    }

    [Fact]
    public async Task IndexesPackagesProjectSettingsAndMetaFilesButNotBinaryOrIgnoredFiles()
    {
        await using AssetIndexHarness harness = await AssetIndexHarness.CreateAsync();
        UnityAssetIndex index = harness.Index;

        Assert.Equal("Packages/com.example.local/Runtime/LocalWidget.prefab", index.GetPath("b000000000000000000000000000000c"));
        Assert.Equal("Library/PackageCache/com.example.ui@1.0.0/Runtime/Image.cs", index.GetPath("d0000000000000000000000000000001"));
        Assert.Equal("Assets/Prefabs", index.GetPath("c0000000000000000000000000000001"));
        Assert.Equal(
            ["Assets/Materials/Steel.mat", "Assets/Shaders/Glow.shadergraph", "Assets/UI/Menu.uss"],
            index.FindReferencingFiles("b0000000000000000000000000000007").Select(r => r.File));
        Assert.Equal(["Assets/Models/Hull.fbx.meta"], index.FindReferencingFiles("b0000000000000000000000000000006").Select(r => r.File));
        Assert.Equal(["ProjectSettings/EditorBuildSettings.asset"], index.FindReferencingFiles("b0000000000000000000000000000003").Select(r => r.File));

        // Binary files and folders Unity ignores (Backup~) are not read.
        Assert.Equal(
            ["Assets/Data/Loadout.asset", "Assets/Prefabs/TankVariant.prefab"],
            index.FindReferencingFiles("b0000000000000000000000000000001").Select(r => r.File));
        Assert.Empty(await index.FindPersistentCallsAsync("Missing", Token));
        Assert.Equal(["Assets/Prefabs/Tank.prefab"], (await index.FindPersistentCallsAsync("Honk", Token)).Select(c => c.File));
    }

    [Fact]
    public async Task RereadsPackageGuidsAfterAPackageUpdate()
    {
        await using AssetIndexHarness harness = await AssetIndexHarness.CreateAsync();
        UnityAssetIndex index = harness.Index;
        Directory.Move(harness.Fixture.GetPath("Library/PackageCache/com.example.ui@1.0.0"), harness.Fixture.GetPath("Library/PackageCache/com.example.ui@2.0.0"));
        harness.Fixture.WriteText("Library/PackageCache/com.example.ui@2.0.0/Runtime/Toggle.cs", "namespace Example.UI\n{\n    public class Toggle\n    {\n    }\n}\n");
        harness.Fixture.WriteText("Library/PackageCache/com.example.ui@2.0.0/Runtime/Toggle.cs.meta", "fileFormatVersion: 2\nguid: d0000000000000000000000000000002\n");

        // Library/PackageCache is not watched; a change of the lock file or of Unity's compiled scripts says it may have changed.
        Assert.Equal("Library/PackageCache/com.example.ui@1.0.0/Runtime/Image.cs", index.GetPath("d0000000000000000000000000000001"));
        harness.Notify(FileChangeKind.Changed, "Library/ScriptAssemblies/Assembly-CSharp.dll");

        Assert.Equal("Library/PackageCache/com.example.ui@2.0.0/Runtime/Image.cs", index.GetPath("d0000000000000000000000000000001"));
        Assert.Equal("Library/PackageCache/com.example.ui@2.0.0/Runtime/Toggle.cs", index.GetPath("d0000000000000000000000000000002"));
    }

    [Fact]
    public async Task FollowsCreatedChangedAndDeletedFiles()
    {
        await using AssetIndexHarness harness = await AssetIndexHarness.CreateAsync(FixtureProject.Basic);
        UnityAssetIndex index = harness.Index;
        string prefab = $"%YAML 1.1\n--- !u!114 &1\nMonoBehaviour:\n  m_GameObject: {{fileID: 0}}\n  m_Script: {{fileID: 11500000, guid: {PlayerScript}, type: 3}}\n  m_MethodName: Heal\n";

        harness.Fixture.WriteText("Assets/Prefabs/Extra.prefab", prefab);
        harness.Fixture.WriteText("Assets/Prefabs/Extra.prefab.meta", "fileFormatVersion: 2\nguid: 0123456789abcdef0123456789abcdef\n");
        harness.Notify(FileChangeKind.Created, "Assets/Prefabs/Extra.prefab");
        harness.Notify(FileChangeKind.Created, "Assets/Prefabs/Extra.prefab.meta");
        Assert.Contains(new AssetReference("Assets/Prefabs/Extra.prefab", 1), index.FindReferencingFiles(PlayerScript));
        Assert.Equal("Assets/Prefabs/Extra.prefab", index.GetPath("0123456789abcdef0123456789abcdef"));
        Assert.Contains("Assets/Prefabs/Extra.prefab", (await index.FindPersistentCallsAsync("Heal", Token)).Select(c => c.File));

        harness.Fixture.WriteText("Assets/Prefabs/Extra.prefab", prefab + $"  other: {{fileID: 1, guid: {PlayerScript}, type: 3}}\n");
        harness.Notify(FileChangeKind.Changed, "Assets/Prefabs/Extra.prefab");
        Assert.Contains(new AssetReference("Assets/Prefabs/Extra.prefab", 2), index.FindReferencingFiles(PlayerScript));

        File.Delete(harness.Fixture.GetPath("Assets/Prefabs/Extra.prefab"));
        File.Delete(harness.Fixture.GetPath("Assets/Prefabs/Extra.prefab.meta"));
        harness.Notify(FileChangeKind.Deleted, "Assets/Prefabs/Extra.prefab");
        harness.Notify(FileChangeKind.Deleted, "Assets/Prefabs/Extra.prefab.meta");
        Assert.DoesNotContain("Assets/Prefabs/Extra.prefab", index.FindReferencingFiles(PlayerScript).Select(r => r.File));
        Assert.Null(index.GetPath("0123456789abcdef0123456789abcdef"));
        Assert.Null(index.GetGuid("Assets/Prefabs/Extra.prefab"));
    }

    [Fact]
    public async Task FollowsRenamedFilesAndFolders()
    {
        await using AssetIndexHarness harness = await AssetIndexHarness.CreateAsync(FixtureProject.Basic);
        UnityAssetIndex index = harness.Index;

        File.Move(harness.Fixture.GetPath("Assets/Scenes/Main.unity"), harness.Fixture.GetPath("Assets/Scenes/Level.unity"));
        File.Move(harness.Fixture.GetPath("Assets/Scenes/Main.unity.meta"), harness.Fixture.GetPath("Assets/Scenes/Level.unity.meta"));
        harness.Notify(FileChangeKind.Renamed, "Assets/Scenes/Level.unity", "Assets/Scenes/Main.unity");
        harness.Notify(FileChangeKind.Renamed, "Assets/Scenes/Level.unity.meta", "Assets/Scenes/Main.unity.meta");
        Assert.Equal(["Assets/Scenes/Level.unity"], index.FindReferencingFiles(PlayerPrefab).Select(r => r.File));
        Assert.Equal("Assets/Scenes/Level.unity", index.GetPath("8f90a1b2c3d4e5f60718293a4b5c6d7e"));

        Directory.Move(harness.Fixture.GetPath("Assets/Prefabs"), harness.Fixture.GetPath("Assets/Characters"));
        harness.Notify(FileChangeKind.Renamed, "Assets/Characters", "Assets/Prefabs");
        Assert.Equal("Assets/Characters/Player.prefab", index.GetPath(PlayerPrefab));
        Assert.Null(index.GetGuid("Assets/Prefabs/Player.prefab"));
        Assert.Equal(
            ["Assets/Characters/Player.prefab", "Assets/Scenes/Level.unity"],
            index.FindReferencingFiles(PlayerScript).Select(r => r.File));

        Directory.Delete(harness.Fixture.GetPath("Assets/Characters"), recursive: true);
        harness.Notify(FileChangeKind.Deleted, "Assets/Characters");
        Assert.Null(index.GetPath(PlayerPrefab));
        Assert.Equal(["Assets/Scenes/Level.unity"], index.FindReferencingFiles(PlayerScript).Select(r => r.File));
    }

    [Fact]
    public async Task IgnoresChangesOutsideTheIndexedFolders()
    {
        await using AssetIndexHarness harness = await AssetIndexHarness.CreateAsync(FixtureProject.Basic);

        harness.Fixture.WriteText("Library/Junk.prefab", $"%YAML 1.1\n  a: {{guid: {PlayerScript}}}\n");
        harness.Fixture.WriteText("Assets/.git/Junk.prefab", $"%YAML 1.1\n  a: {{guid: {PlayerScript}}}\n");
        harness.Notify(FileChangeKind.Created, "Library/Junk.prefab");
        harness.Notify(FileChangeKind.Created, "Assets/.git/Junk.prefab");

        Assert.Equal(2, harness.Index.FindReferencingFiles(PlayerScript).Count);
    }

    [Fact(Timeout = TestTimeouts.Watcher)]
    public async Task RebuildsAfterLostWatcherEvents()
    {
        await using AssetIndexHarness harness = await AssetIndexHarness.CreateAsync(FixtureProject.Basic);
        harness.Fixture.WriteText("Assets/Prefabs/Late.prefab", $"%YAML 1.1\n  a: {{fileID: 1, guid: {PlayerScript}, type: 3}}\n");

        harness.Index.OnFileChanged(new FileChange(FileChangeKind.Overflow, string.Empty));

        await WaitForAsync(() => harness.Index.FindReferencingFiles(PlayerScript).Any(r => r.File == "Assets/Prefabs/Late.prefab"), TestContext.Current.CancellationToken);
        Assert.Equal(AssetIndexState.Ready, harness.Index.State);
    }

    [Fact(Timeout = TestTimeouts.Watcher)]
    public async Task FollowsTheSessionsFileWatcher()
    {
        await using AssetIndexHarness harness = await AssetIndexHarness.CreateAsync(FixtureProject.Basic, watchFiles: true);

        harness.Fixture.WriteText("Assets/Prefabs/Watched.prefab", $"%YAML 1.1\n  a: {{fileID: 1, guid: {PlayerScript}, type: 3}}\n");

        await WaitForAsync(() => harness.Index.FindReferencingFiles(PlayerScript).Any(r => r.File == "Assets/Prefabs/Watched.prefab"), TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task StaysOffWhenDisabledInTheConfiguration()
    {
        UnilensConfiguration configuration = UnilensConfiguration.Parse("""{ "assets": { "enabled": false } }""", "/tmp");
        await using AssetIndexHarness harness = await AssetIndexHarness.CreateAsync(FixtureProject.Basic, configuration);

        Assert.Equal(AssetIndexState.Disabled, harness.Index.State);
        Assert.Contains("assets.enabled", harness.Index.StatusText, StringComparison.Ordinal);
        Assert.False(await harness.Index.WaitUntilReadyAsync(TimeSpan.FromSeconds(1), Token));
        Assert.Null(harness.Index.GetGuid("Assets/Prefabs/Player.prefab"));
        Assert.StartsWith("The asset index is off", await harness.FindAsync("Player"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ReportsProgressWhileNotBuilt()
    {
        using FixtureProject fixture = FixtureProject.Create();
        ProjectSession session = fixture.CreateSession();
        using UnityAssetIndex index = new(session) { WaitTimeout = TimeSpan.FromMilliseconds(50) };
        SymbolsAndServices services = new(session, index);

        Assert.Equal(AssetIndexState.Building, index.State);
        Assert.Equal("building after the workspace loads", index.StatusText);
        Assert.Empty(index.FindReferencingFiles(PlayerScript));
        string text = await services.References.FindAsync(session.CurrentSolution, "Player", null, false, 10, Token);
        Assert.Equal("The asset index is not ready yet (building after the workspace loads). Try again in a few seconds.", text);
    }

    [Fact]
    public void TheModuleReplacesTheNullIndexAndRunsTheBuildInTheBackground()
    {
        using FixtureProject fixture = FixtureProject.Create();
        ProjectSession session = fixture.CreateSession();
        IServiceCollection services = new ServiceCollection().AddUnilens(session, typeof(UnityAssetIndex).Assembly);

        ServiceDescriptor index = Assert.Single(services, d => d.ServiceType == typeof(IUnityAssetIndex));
        Assert.NotNull(index.ImplementationFactory);
        Assert.Contains(services, d => d.ServiceType == typeof(UnityAssetIndex) && d.Lifetime == ServiceLifetime.Singleton);
        Assert.Contains(services, d => d.ServiceType == typeof(IUnilensBackgroundTask) && d.ImplementationFactory is not null);
        Assert.Contains(services, d => d.ServiceType == typeof(AssetReferenceService));
        Assert.Contains(services, d => d.ServiceType == typeof(SerializedFieldService));
    }

    private static async Task WaitForAsync(Func<bool> condition, CancellationToken cancellationToken)
    {
        DateTime deadline = DateTime.UtcNow.AddSeconds(20);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "The index did not see the change in time.");
            await Task.Delay(50, cancellationToken);
        }
    }

    private sealed class SymbolsAndServices(ProjectSession session, UnityAssetIndex index)
    {
        public AssetReferenceService References { get; } = new(session, new SymbolResolver(session), index, new SerializedFieldService(session, new SymbolResolver(session), index));
    }
}
