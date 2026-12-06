using Microsoft.Extensions.DependencyInjection;
using Unilens.Assets;
using Unilens.Features.Assets;
using Unilens.Features.Refactoring;
using Unilens.Modules;
using Unilens.Symbols;
using Unilens.Tests.Infrastructure;
using Unilens.Workspace;

namespace Unilens.Tests.Integration;

/// <summary>
/// Rename and safe delete composed as the daemon composes them (every module, the real asset index built in the
/// background), on a copy of BasicProject.
/// </summary>
public sealed class RefactoringWithAssetIndexTests : IAsyncDisposable
{
    private readonly FixtureProject _fixture = FixtureProject.Create();
    private readonly CancellationTokenSource _stopping = new();
    private ServiceProvider? _provider;
    private Task _background = Task.CompletedTask;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private ServiceProvider Services => _provider!;

    [Fact]
    public async Task TheDaemonCompositionUsesTheRealAssetIndex()
    {
        await LoadAsync();

        Assert.IsType<UnityAssetIndex>(Services.GetRequiredService<IUnityAssetIndex>());
        Assert.Same(Services.GetRequiredService<IUnityAssetIndex>(), Services.GetRequiredService<UnityAssetLookup>().Index);
        Assert.Single(Services.GetServices<IUnilensBackgroundTask>());
    }

    [Fact]
    public async Task RenamingASerializedFieldNamesTheAssetsThatStoreIt()
    {
        await LoadAsync();
        string before = _fixture.ReadText("Assets/Scripts/Player.cs");

        string output = await RenameAsync("Game.Player.health", "hitPoints");

        Assert.StartsWith("Preview of rename field Game.Player.health to hitPoints:", output, StringComparison.Ordinal);
        Assert.Contains("Assets/Scripts/Player.cs:18:38  [SerializeField] private int hitPoints = MaxHealth;", output, StringComparison.Ordinal);
        Assert.Contains(
            "Assets with data of the field (2; [FormerlySerializedAs] keeps it): Assets/Prefabs/Player.prefab (1), Assets/Scenes/Main.unity (1, prefab overrides)",
            output,
            StringComparison.Ordinal);
        Assert.DoesNotContain("Assets were not checked", output, StringComparison.Ordinal);

        // BasicProject's UnityEngine stub has no FormerlySerializedAs, so the rename says the data would be lost.
        Assert.Contains("FormerlySerializedAsAttribute is not referenced, so [FormerlySerializedAs(\"health\")] was not added", output, StringComparison.Ordinal);
        Assert.Equal(before, _fixture.ReadText("Assets/Scripts/Player.cs"));
    }

    [Fact]
    public async Task RenamingAMethodThatAUnityEventCallsWarnsAboutTheScene()
    {
        await LoadAsync();

        string output = await RenameAsync("Game.Player.Heal", "Restore");

        Assert.Contains(
            "UnityEvents in assets call Heal by name (m_MethodName) and are not changed; reassign them in Unity: Assets/Scenes/Main.unity",
            output,
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task SafeDeleteRefusesAScriptThatAPrefabUsesEvenWithForce()
    {
        RemoveCodeReferencesToPlayer();
        await LoadAsync();

        foreach (bool force in new[] { false, true })
        {
            string output = await DeleteAsync("Game.Player", force);

            Assert.Equal(
                "Not deleted: assets use the script of class Game.Player (GUID a1b2c3d4e5f60718293a4b5c6d7e8f90): " +
                "Assets/Prefabs/Player.prefab, Assets/Scenes/Main.unity. Remove it from them in Unity first.",
                output);
        }

        Assert.True(File.Exists(_fixture.GetPath("Assets/Scripts/Player.cs")));
    }

    [Fact]
    public async Task SafeDeleteOfAFieldThatAPrefabStoresNeedsForce()
    {
        await LoadAsync();

        string refused = await DeleteAsync("Game.Player.history", force: false);
        string forced = await DeleteAsync("Game.Player.history", force: true);

        Assert.StartsWith("Not deleted:", refused, StringComparison.Ordinal);
        Assert.Contains("assets hold data of the field: Assets/Prefabs/Player.prefab", refused, StringComparison.Ordinal);
        Assert.StartsWith("Preview of delete field Game.Player.history:", forced, StringComparison.Ordinal);
    }

    public async ValueTask DisposeAsync()
    {
        await _stopping.CancelAsync();
        try
        {
            await _background;
        }
        catch (OperationCanceledException)
        {
            // Stopped.
        }

        if (_provider is not null)
        {
            await _provider.DisposeAsync();
        }

        _stopping.Dispose();
        _fixture.Dispose();
    }

    private async Task LoadAsync()
    {
        ProjectSession session = await _fixture.LoadAsync();
        ServiceCollection services = new();
        services.AddUnilens(session, typeof(UnilensServices).Assembly);
        _provider = services.BuildServiceProvider();
        _background = Task.WhenAll(_provider.GetServices<IUnilensBackgroundTask>().Select(task => task.RunAsync(_stopping.Token)));
        IUnityAssetIndex index = Services.GetRequiredService<IUnityAssetIndex>();
        Assert.True(await index.WaitUntilReadyAsync(TimeSpan.FromMinutes(1), Token), index.StatusText);
    }

    private async Task<string> RenameAsync(string symbol, string newName)
    {
        ProjectSession session = Services.GetRequiredService<ProjectSession>();
        return await Services.GetRequiredService<RenameService>().RenameAsync(
            await session.GetSynchronizedSolutionAsync(null, Token), SymbolQuery.ByName(symbol), newName, new RenameOptions(Preview: true), Token);
    }

    private async Task<string> DeleteAsync(string symbol, bool force)
    {
        ProjectSession session = Services.GetRequiredService<ProjectSession>();
        return await Services.GetRequiredService<SafeDeleteService>().DeleteAsync(
            await session.GetSynchronizedSolutionAsync(null, Token), SymbolQuery.ByName(symbol), new SafeDeleteOptions(Preview: true, Force: force), Token);
    }

    /// <summary>Leaves the prefab and the scene as the only users of Player, so safe delete gets past the code references.</summary>
    private void RemoveCodeReferencesToPlayer()
    {
        _fixture.WriteText("Assets/Scripts/Spawner.cs", "using UnityEngine;\n\nnamespace Game\n{\n    public class Spawner : MonoBehaviour\n    {\n        public GameObject prefab;\n    }\n}\n");
        _fixture.WriteText(
            "Assets/Scripts/Abilities/Abilities.cs",
            "using System;\nusing UnityEngine;\n\nnamespace Game\n{\n    public interface IAbility\n    {\n        void Use(Component owner);\n    }\n\n" +
            "    [Serializable]\n    public class Dash : IAbility\n    {\n        public float distance = 3f;\n\n        public void Use(Component owner)\n        {\n        }\n    }\n}\n");
        _fixture.WriteText(
            "Assets/Editor/PlayerEditor.cs",
            "using UnityEditor;\nusing UnityEngine;\n\nnamespace GameEditor\n{\n    [CustomEditor(typeof(MonoBehaviour))]\n    public class PlayerEditor : Editor\n    {\n    }\n}\n");
        File.Delete(_fixture.GetPath("Assets/Scripts/Generated/NotInProject.cs"));
    }
}
