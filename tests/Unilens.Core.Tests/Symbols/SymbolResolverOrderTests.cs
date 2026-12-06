using Microsoft.CodeAnalysis;
using Unilens.Symbols;
using Unilens.Tests.Infrastructure;
using Unilens.Workspace;

namespace Unilens.Tests.Symbols;

/// <summary>Candidates and suggestions come in an order of their own, not in the order of the documents.</summary>
public sealed class SymbolResolverOrderTests : IDisposable
{
    private readonly FixtureProject _fixture = FixtureProject.Create();

    public void Dispose() => _fixture.Dispose();

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task AmbiguousCandidatesKeepTheirOrderWhenAFileComesBack()
    {
        string alpha = _fixture.WriteText("Assets/Scripts/Order/Alpha.cs", "namespace Game { public class AlphaOrder { public const string OrderTag = \"a\"; } }");
        _fixture.WriteText("Assets/Scripts/Order/Beta.cs", "namespace Game { public class BetaOrder { public const string OrderTag = \"b\"; } }");
        ProjectSession session = await _fixture.LoadAsync();
        SymbolResolver resolver = new(session);
        string before = resolver.FormatFailure(await resolver.ResolveAsync(session.CurrentSolution, SymbolQuery.ByName("OrderTag"), Token));

        // A branch switch takes the file away and brings it back: it becomes the last document of its project.
        File.Delete(alpha);
        await session.GetSynchronizedSolutionAsync([alpha], Token);
        _fixture.WriteText("Assets/Scripts/Order/Alpha.cs", "namespace Game { public class AlphaOrder { public const string OrderTag = \"a\"; } }");
        Solution solution = await session.GetSynchronizedSolutionAsync([alpha], Token);
        string after = resolver.FormatFailure(await resolver.ResolveAsync(solution, SymbolQuery.ByName("OrderTag"), Token));

        Assert.Equal(before, after);
        Assert.True(after.IndexOf("AlphaOrder", StringComparison.Ordinal) < after.IndexOf("BetaOrder", StringComparison.Ordinal), after);
    }

    [Fact]
    public async Task SuggestionsAreRankedByHowWellTheNameMatches()
    {
        _fixture.WriteText("Assets/Scripts/Quux/Names.cs", "namespace Game { public class MyQuux { } public class QuuxHolderLonger { } public class QuuxHolder { } }");
        ProjectSession session = await _fixture.LoadAsync();

        SymbolResolution resolution = await new SymbolResolver(session).ResolveAsync(session.CurrentSolution, SymbolQuery.ByName("Quux"), Token);

        SymbolResolution.NotFound notFound = Assert.IsType<SymbolResolution.NotFound>(resolution);
        Assert.Equal(["Game.QuuxHolder", "Game.QuuxHolderLonger", "Game.MyQuux"], notFound.Suggestions);
        Assert.Null(notFound.Note);
    }
}
