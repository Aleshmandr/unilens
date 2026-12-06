using Microsoft.CodeAnalysis;
using Unilens.Assets;
using Unilens.Symbols;
using Unilens.Tests.Infrastructure;
using Unilens.Tools;
using Unilens.Workspace;

namespace Unilens.Tests.Workspace;

/// <summary>
/// How the workspace keeps its file set and what it reports about it through a branch switch: scripts that leave and
/// come back, batches of changes whose events miss files, scripts of assemblies without a project, and the warm-up.
/// </summary>
public sealed class FileSetTrackingTests : IDisposable
{
    private readonly FixtureProject _fixture = FixtureProject.Create();

    public void Dispose() => _fixture.Dispose();

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task WorkspaceStatusAppliesPendingChangesAndCountsTheCurrentFiles()
    {
        ProjectSession session = await _fixture.LoadAsync();
        WorkspaceTools tools = new(session, new NullUnityAssetIndex());
        Assert.Contains("(1 not in the project files yet", await tools.WorkspaceStatus(Token), StringComparison.Ordinal);

        // The watcher saw the file; no tool has synced since.
        session.Watcher.MarkDirty(_fixture.WriteText("Assets/Scripts/Added.cs", "namespace Game { public class Added { } }"));
        string status = await tools.WorkspaceStatus(Token);

        Assert.Contains("(2 not in the project files yet", status, StringComparison.Ordinal);
        Assert.Single(session.FindDocuments(session.CurrentSolution, "Assets/Scripts/Added.cs"));
        File.Delete(_fixture.GetPath("Assets/Scripts/Added.cs"));
        session.Watcher.MarkDirty(_fixture.GetPath("Assets/Scripts/Added.cs"));
        Assert.Contains("(1 not in the project files yet", await tools.WorkspaceStatus(Token), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ScriptsOfAnAssemblyWithoutAProjectAreTrackedAndExplained()
    {
        ProjectSession session = await _fixture.LoadAsync();
        // A branch brings an assembly definition Unity has not written a project file for yet.
        string definition = _fixture.WriteText("Assets/Feature/Feature.Runtime.asmdef", "{ \"name\": \"Feature.Runtime\" }");
        string first = _fixture.WriteText("Assets/Feature/FeatureBehaviour.cs", "namespace Feature { public class FeatureBehaviour { } }");
        await session.GetSynchronizedSolutionAsync([definition, first], Token);

        Assert.Equal([first], session.UnassignedSourceFiles);
        string second = _fixture.WriteText("Assets/Feature/FeatureState.cs", "namespace Feature { public class FeatureState { } }");
        await session.GetSynchronizedSolutionAsync([second], Token);
        Assert.Equal([first, second], session.UnassignedSourceFiles);
        Assert.Empty(session.FindDocuments(session.CurrentSolution, second));

        string reason = Assert.IsType<string>(session.DescribeFileNotLoaded("Assets/Feature/FeatureState.cs"));
        Assert.Contains("Feature.Runtime", reason, StringComparison.Ordinal);
        Assert.Contains("Regenerate project files", reason, StringComparison.Ordinal);
        Assert.Null(session.DescribeFileNotLoaded("Assets/Scripts/Player.cs"));

        SymbolResolution resolution = await new SymbolResolver(session).ResolveAsync(session.CurrentSolution, SymbolQuery.ByName("FeatureState"), Token);
        SymbolResolution.NotFound notFound = Assert.IsType<SymbolResolution.NotFound>(resolution);
        Assert.Contains("Assets/Feature/FeatureState.cs", notFound.Note, StringComparison.Ordinal);
        string status = await new WorkspaceTools(session, new NullUnityAssetIndex()).WorkspaceStatus(Token);
        Assert.Contains("Not loaded: 2 scripts", status, StringComparison.Ordinal);

        File.Delete(first);
        await session.GetSynchronizedSolutionAsync([first], Token);
        Assert.Equal([second], session.UnassignedSourceFiles);
    }

    [Fact]
    public async Task AListedScriptThatComesBackGoesToTheProjectThatListsIt()
    {
        // Stale project files list a script under Game.Core's folder in Assembly-CSharp; Unity's rules would say Game.Core.
        _fixture.WriteText("Assembly-CSharp.csproj", _fixture.ReadText("Assembly-CSharp.csproj").Replace(
            "<Compile Include=\"Assets\\Scripts\\Player.cs\" />",
            "<Compile Include=\"Assets\\Scripts\\Player.cs\" /><Compile Include=\"Assets\\Game\\Core\\Legacy.cs\" />",
            StringComparison.Ordinal));
        string legacy = _fixture.WriteText("Assets/Game/Core/Legacy.cs", "namespace Game { public class Legacy { } }");
        ProjectSession session = await _fixture.LoadAsync();
        Assert.Equal("Assembly-CSharp", Assert.Single(session.FindDocuments(session.CurrentSolution, legacy)).Project.Name);

        File.Delete(legacy);
        Assert.Empty(session.FindDocuments(await session.GetSynchronizedSolutionAsync([legacy], Token), legacy));
        _fixture.WriteText("Assets/Game/Core/Legacy.cs", "namespace Game { public class Legacy { } }");
        Solution solution = await session.GetSynchronizedSolutionAsync([legacy], Token);

        Assert.Equal("Assembly-CSharp", Assert.Single(session.FindDocuments(solution, legacy)).Project.Name);
    }

    [Fact]
    public async Task ALargeBatchComparesTheScriptsOnDiskWithTheWorkspace()
    {
        ProjectSession session = await _fixture.LoadAsync();
        // Changes the events of a branch switch did not name: a new script, a deleted one, a new assembly definition.
        string added = _fixture.WriteText("Assets/Scripts/Unreported.cs", "namespace Game { public class Unreported { } }");
        File.Delete(_fixture.GetPath("Assets/Scripts/HealButton.cs"));
        _fixture.WriteText("Assets/Feature/Feature.Runtime.asmdef", "{ \"name\": \"Feature.Runtime\" }");
        string unassigned = _fixture.WriteText("Assets/Feature/FeatureBehaviour.cs", "namespace Feature { public class FeatureBehaviour { } }");
        for (int index = 0; index < ProjectSession.LargeChangeBatch; index++)
        {
            session.Watcher.MarkDirty(_fixture.GetPath($"Assets/Art/Texture{index}.png"));
        }

        Solution solution = await session.GetSynchronizedSolutionAsync(null, Token);

        Assert.Equal("Assembly-CSharp", Assert.Single(session.FindDocuments(solution, added)).Project.Name);
        Assert.Empty(session.FindDocuments(solution, "Assets/Scripts/HealButton.cs"));
        Assert.Equal([unassigned], session.UnassignedSourceFiles);
    }

    [Fact]
    public async Task ASmallBatchDoesNotRescan()
    {
        ProjectSession session = await _fixture.LoadAsync();
        string unreported = _fixture.WriteText("Assets/Scripts/Unreported.cs", "namespace Game { public class Unreported { } }");
        session.Watcher.MarkDirty(_fixture.GetPath("Assets/Art/Texture.png"));

        Solution solution = await session.GetSynchronizedSolutionAsync(null, Token);

        Assert.Empty(session.FindDocuments(solution, unreported));
    }

    [Fact]
    public async Task TheWarmUpRunsAgainAfterManyDocumentsChange()
    {
        ProjectSession session = await _fixture.LoadAsync(warmUp: true);
        WarmUpResult first = await WaitForWarmUpAsync(session, null);
        Assert.Equal(0, first.Projects.Sum(p => p.ErrorCount));

        // One edited file: the result stays, marked as older than the files.
        await session.GetSynchronizedSolutionAsync([_fixture.WriteText("Assets/Scripts/Small.cs", "namespace Game { public class Small { } }")], Token);
        Assert.True(session.IsWarmUpOutdated);
        Assert.Same(first, session.WarmUp);
        Assert.False(session.IsWarmingUp);

        List<string> paths = [_fixture.WriteText("Assets/Scripts/Broken.cs", "namespace Game { public class Broken { Missing value; } }")];
        for (int index = 0; index < ProjectSession.WarmUpAfterDocumentChanges; index++)
        {
            paths.Add(_fixture.WriteText($"Assets/Scripts/Many/Script{index}.cs", $"namespace Game {{ public class Script{index} {{ }} }}"));
        }

        await session.GetSynchronizedSolutionAsync(paths, Token);
        WarmUpResult second = await WaitForWarmUpAsync(session, first);

        Assert.Equal(1, second.Projects.Single(p => p.ProjectName == "Assembly-CSharp").ErrorCount);
        Assert.False(session.IsWarmUpOutdated);
    }

    [Fact]
    public async Task ProjectIdsAreTheSameInEverySession()
    {
        ProjectSession one = await _fixture.LoadAsync();
        ProjectSession two = await _fixture.LoadAsync();

        Assert.Equal(
            one.CurrentSolution.Projects.Select(p => (p.Name, p.Id.Id)).Order(),
            two.CurrentSolution.Projects.Select(p => (p.Name, p.Id.Id)).Order());
    }

    private static async Task<WarmUpResult> WaitForWarmUpAsync(ProjectSession session, WarmUpResult? previous)
    {
        DateTime deadline = DateTime.UtcNow.AddMinutes(2);
        while ((session.IsWarmingUp || session.WarmUp is null || ReferenceEquals(session.WarmUp, previous)) && DateTime.UtcNow < deadline)
        {
            await Task.Delay(50, Token);
        }

        return Assert.IsType<WarmUpResult>(session.WarmUp);
    }
}
