using Microsoft.CodeAnalysis;
using Unilens.Symbols;
using Unilens.Tests.Infrastructure;
using Unilens.Workspace;

namespace Unilens.Tests.Symbols;

/// <summary>One loaded fixture shared by the resolver tests; they never change its scripts or project files.</summary>
public sealed class SymbolResolverFixture : IAsyncLifetime
{
    public FixtureProject Fixture { get; } = FixtureProject.Create();

    public ProjectSession Session { get; private set; } = null!;

    public async ValueTask InitializeAsync() => Session = await Fixture.LoadAsync();

    public ValueTask DisposeAsync()
    {
        Fixture.Dispose();
        return ValueTask.CompletedTask;
    }
}

public sealed class SymbolResolverTests(SymbolResolverFixture shared) : IClassFixture<SymbolResolverFixture>
{
    private readonly ProjectSession _session = shared.Session;
    private readonly FixtureProject _fixture = shared.Fixture;

    [Theory]
    [InlineData("Player", "T:Game.Player")]
    [InlineData("Game.Player", "T:Game.Player")]
    [InlineData("global::Game.Player", "T:Game.Player")]
    [InlineData("Player.Heal", "M:Game.Player.Heal(System.Int32)")]
    [InlineData("Game.Player.Heal", "M:Game.Player.Heal(System.Int32)")]
    [InlineData("Player.TakeDamage(int)", "M:Game.Player.TakeDamage(System.Int32)")]
    [InlineData("Player.TakeDamage(System.Int32, string)", "M:Game.Player.TakeDamage(System.Int32,System.String)")]
    [InlineData("Player.health", "F:Game.Player.health")]
    [InlineData("Player.Health", "P:Game.Player.Health")]
    [InlineData("Player.Damaged", "E:Game.Player.Damaged")]
    [InlineData("Player.DisplayName", "P:Game.Player.DisplayName")]
    [InlineData("Game.Spawner", "T:Game.Spawner")]
    [InlineData("Core.Spawner", "T:Game.Core.Spawner")]
    [InlineData("Core.Spawner.Spawner", "M:Game.Core.Spawner.#ctor(System.Int32)")]
    [InlineData("Game.Core.Spawner..ctor", "M:Game.Core.Spawner.#ctor(System.Int32)")]
    [InlineData("Game.Core.Spawner.#ctor", "M:Game.Core.Spawner.#ctor(System.Int32)")]
    [InlineData("IDamageable.TakeDamage", "M:Game.Core.IDamageable.TakeDamage(System.Int32)")]
    [InlineData("Team.Blue", "F:Game.Core.Team.Blue")]
    [InlineData("PlayerEditor.OnInspectorGUI", "M:GameEditor.PlayerEditor.OnInspectorGUI")]
    [InlineData("M:Game.Player.TakeDamage(System.Int32)", "M:Game.Player.TakeDamage(System.Int32)")]
    [InlineData("T:Game.Core.Stats", "T:Game.Core.Stats")]
    public async Task ResolvesNamesAndIds(string symbol, string expectedId)
    {
        SymbolResolution resolution = await ResolveAsync(SymbolQuery.ByName(symbol));

        SymbolResolution.Found found = Assert.IsType<SymbolResolution.Found>(resolution);
        Assert.Equal(expectedId, SymbolFormat.GetDocumentationId(found.Symbol));
    }

    [Fact]
    public async Task ResolvesANamespace()
    {
        SymbolResolution.Found found = Assert.IsType<SymbolResolution.Found>(await ResolveAsync(SymbolQuery.ByName("Game.Core")));

        Assert.IsAssignableFrom<INamespaceSymbol>(found.Symbol);
    }

    [Fact]
    public async Task ReportsTheDeclaringProject()
    {
        SymbolResolution.Found found = Assert.IsType<SymbolResolution.Found>(await ResolveAsync(SymbolQuery.ByName("Stats")));

        Assert.Equal("Game.Core", found.Project.Name);
    }

    [Theory]
    [InlineData("MathTools.Clamp", "M:Example.Tools.MathTools.Clamp(System.Int32,System.Int32,System.Int32)")]
    [InlineData("UnityEngine.MonoBehaviour", "T:UnityEngine.MonoBehaviour")]
    [InlineData("UnityEvent<T>", "T:UnityEngine.Events.UnityEvent`1")]
    [InlineData("UnityEvent`1", "T:UnityEngine.Events.UnityEvent`1")]
    public async Task FallsBackToReferencedAssemblies(string symbol, string expectedId)
    {
        SymbolResolution.Found found = Assert.IsType<SymbolResolution.Found>(await ResolveAsync(SymbolQuery.ByName(symbol)));

        Assert.Equal(expectedId, SymbolFormat.GetDocumentationId(found.Symbol));
        Assert.DoesNotContain(found.Symbol.Locations, l => l.IsInSource);
    }

    [Theory]
    [InlineData("Spawner", 2)]
    [InlineData("TakeDamage", 3)]
    [InlineData("Player.TakeDamage", 2)]
    [InlineData("Health", 2)]
    [InlineData("UnityEvent", 2)]
    public async Task ListsCandidatesOfAnAmbiguousName(string symbol, int count)
    {
        SymbolResolution resolution = await ResolveAsync(SymbolQuery.ByName(symbol));

        SymbolResolution.Ambiguous ambiguous = Assert.IsType<SymbolResolution.Ambiguous>(resolution);
        Assert.Equal(count, ambiguous.Candidates.Length);
    }

    [Fact]
    public async Task FormatsAmbiguityWithIdsToPassBack()
    {
        SymbolResolution resolution = await ResolveAsync(SymbolQuery.ByName("Player.TakeDamage"));

        string text = new SymbolResolver(_session).FormatFailure(resolution);

        Assert.StartsWith("2 symbols match.", text, StringComparison.Ordinal);
        Assert.Contains("M:Game.Player.TakeDamage(System.Int32)  method", text, StringComparison.Ordinal);
        Assert.Contains("Assets/Scripts/Player.cs:", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task NarrowsByKind()
    {
        Assert.IsType<SymbolResolution.Found>(await ResolveAsync(SymbolQuery.ByName("Player", kind: "class")));
        Assert.IsType<SymbolResolution.Found>(await ResolveAsync(SymbolQuery.ByName("Stats", kind: "struct")));
        Assert.IsType<SymbolResolution.NotFound>(await ResolveAsync(SymbolQuery.ByName("Player", kind: "struct")));

        SymbolResolution.NotFound unknown = Assert.IsType<SymbolResolution.NotFound>(await ResolveAsync(SymbolQuery.ByName("Player", kind: "widget")));
        Assert.StartsWith("Unknown kind 'widget'", unknown.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ATypeNamedLikeItsNamespaceIsFoundByItsQualifiedName()
    {
        using FixtureProject fixture = FixtureProject.Create();
        fixture.WriteText("Assets/Scripts/Menu.cs", "namespace Game.Menu\n{\n    public class Menu\n    {\n        public Menu(int size) { }\n    }\n}\n");
        ProjectSession session = await fixture.LoadAsync();
        SymbolResolver resolver = new(session);
        Solution solution = await session.GetSynchronizedSolutionAsync(null, TestContext.Current.CancellationToken);

        async Task<string> IdOf(SymbolQuery query) =>
            SymbolFormat.GetDocumentationId(Assert.IsType<SymbolResolution.Found>(await resolver.ResolveAsync(solution, query, TestContext.Current.CancellationToken)).Symbol);

        Assert.Equal("T:Game.Menu.Menu", await IdOf(SymbolQuery.ByName("Game.Menu.Menu")));
        Assert.Equal("T:Game.Menu.Menu", await IdOf(SymbolQuery.ByName("Menu.Menu")));
        Assert.Equal("T:Game.Menu.Menu", await IdOf(SymbolQuery.ByName("Game.Menu.Menu", kind: "class")));
        Assert.Equal("M:Game.Menu.Menu.#ctor(System.Int32)", await IdOf(SymbolQuery.ByName("Menu.Menu", kind: "constructor")));
        Assert.Equal("M:Game.Menu.Menu.#ctor(System.Int32)", await IdOf(SymbolQuery.ByName("Menu.Menu(int)")));
        Assert.Equal("M:Game.Menu.Menu.#ctor(System.Int32)", await IdOf(SymbolQuery.ByName("Menu..ctor")));
    }

    [Fact]
    public async Task ParametersMayCarryModifiersNamesAndDefaultsAsTheToolsPrintThem()
    {
        using FixtureProject fixture = FixtureProject.Create();
        fixture.WriteText(
            "Assets/Scripts/Registry.cs",
            "namespace Game\n{\n    public static class Registry\n    {\n" +
            "        public static bool TryGet(string id, out int value) { value = 0; return false; }\n" +
            "        public static void Init(in long context) { }\n" +
            "        public static void Add(this string text, params int[] values) { }\n" +
            "        public static void Bump(ref int counter) { }\n" +
            "        public static void Bump(int counter, int step = 1) { }\n" +
            "        public static void Bump(int counter) { }\n" +
            "    }\n}\n");
        ProjectSession session = await fixture.LoadAsync();
        SymbolResolver resolver = new(session);
        Solution solution = await session.GetSynchronizedSolutionAsync(null, TestContext.Current.CancellationToken);

        Task<SymbolResolution> Resolve(string symbol) => resolver.ResolveAsync(solution, SymbolQuery.ByName(symbol), TestContext.Current.CancellationToken);
        async Task<string> IdOf(string symbol) => SymbolFormat.GetDocumentationId(Assert.IsType<SymbolResolution.Found>(await Resolve(symbol)).Symbol);

        Assert.Equal("M:Game.Registry.TryGet(System.String,System.Int32@)", await IdOf("Registry.TryGet(string, out int)"));
        Assert.Equal("M:Game.Registry.TryGet(System.String,System.Int32@)", await IdOf("Registry.TryGet(string id, out int value)"));
        Assert.Equal("M:Game.Registry.TryGet(System.String,System.Int32@)", await IdOf("Registry.TryGet(string, int)"));
        Assert.Equal("M:Game.Registry.Init(System.Int64@)", await IdOf("Registry.Init(in long)"));
        Assert.Equal("M:Game.Registry.Add(System.String,System.Int32[])", await IdOf("Registry.Add(this string text, params int[] values)"));
        // A written ref kind tells overloads apart that differ only in it.
        Assert.Equal("M:Game.Registry.Bump(System.Int32@)", await IdOf("Registry.Bump(ref int)"));
        Assert.Equal("M:Game.Registry.Bump(System.Int32,System.Int32)", await IdOf("Registry.Bump(int counter, int step = 1)"));
        Assert.IsType<SymbolResolution.NotFound>(await Resolve("Registry.TryGet(string, ref int)"));
    }

    [Fact]
    public async Task SuggestsTheTypeBeforeSameNamedMembers()
    {
        using FixtureProject fixture = FixtureProject.Create();
        string fields = string.Concat(Enumerable.Range(1, 12).Select(i => $"    public class User{i:D2} {{ private Game.Health.EntityHealth entityHealth; }}\n"));
        fixture.WriteText("Assets/Scripts/EntityHealth.cs", "namespace Game.Health\n{\n    public class EntityHealth { }\n}\n" + fields);
        ProjectSession session = await fixture.LoadAsync();
        Solution solution = await session.GetSynchronizedSolutionAsync(null, TestContext.Current.CancellationToken);

        SymbolResolution.NotFound notFound = Assert.IsType<SymbolResolution.NotFound>(
            await new SymbolResolver(session).ResolveAsync(solution, SymbolQuery.ByName("entityhealth"), TestContext.Current.CancellationToken));

        Assert.Equal("Game.Health.EntityHealth", notFound.Suggestions[0]);
    }

    [Fact]
    public async Task ABlankKindIsNoFilter()
    {
        SymbolResolution resolution = await ResolveAsync(SymbolQuery.ByName("Player.Heal", kind: ""));

        Assert.Equal("M:Game.Player.Heal(System.Int32)", SymbolFormat.GetDocumentationId(Assert.IsType<SymbolResolution.Found>(resolution).Symbol));
        Assert.Equal(new SymbolQuery(File: "Assets/Scripts/Player.cs", Line: 3), SymbolQuery.FromArguments(" ", "Assets/Scripts/Player.cs", 3, null, "", ""));
    }

    [Fact]
    public async Task NeverSuggestsTheNameItWasGiven()
    {
        SymbolResolution.NotFound notFound = Assert.IsType<SymbolResolution.NotFound>(await ResolveAsync(SymbolQuery.ByName("Game.Player", kind: "struct")));

        Assert.Equal("No symbol named 'Game.Player' was found of kind struct.", notFound.Message);
        Assert.DoesNotContain("Game.Player", notFound.Suggestions);
    }

    [Fact]
    public async Task SuggestsNamesWithAnotherCase()
    {
        SymbolResolution.NotFound notFound = Assert.IsType<SymbolResolution.NotFound>(await ResolveAsync(SymbolQuery.ByName("player")));

        Assert.Contains("Game.Player", notFound.Suggestions);
        Assert.Contains("Did you mean: ", new SymbolResolver(_session).FormatFailure(notFound), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExplainsANameThatMatchesNothing()
    {
        SymbolResolution.NotFound notFound = Assert.IsType<SymbolResolution.NotFound>(await ResolveAsync(SymbolQuery.ByName("Nonexistent.Thing")));

        Assert.Equal("No symbol named 'Nonexistent.Thing' was found.", notFound.Message);
    }

    [Fact]
    public async Task ResolvesANameOnALine()
    {
        int line = LineOf("Assets/Scripts/Spawner.cs", "player.TakeDamage(1);");

        SymbolResolution.Found found = Assert.IsType<SymbolResolution.Found>(
            await ResolveAsync(SymbolQuery.ByNameOnLine("Assets/Scripts/Spawner.cs", line, "TakeDamage")));

        Assert.Equal("M:Game.Player.TakeDamage(System.Int32)", SymbolFormat.GetDocumentationId(found.Symbol));
    }

    [Fact]
    public async Task ResolvesAPosition()
    {
        int line = LineOf("Assets/Scripts/Spawner.cs", "player.TakeDamage(1);");
        int column = _fixture.ReadText("Assets/Scripts/Spawner.cs").Split('\n')[line - 1].IndexOf("TakeDamage", StringComparison.Ordinal) + 1;

        SymbolResolution.Found found = Assert.IsType<SymbolResolution.Found>(
            await ResolveAsync(SymbolQuery.ByPosition("Assets/Scripts/Spawner.cs", line, column)));

        Assert.Equal("M:Game.Player.TakeDamage(System.Int32)", SymbolFormat.GetDocumentationId(found.Symbol));
        Assert.Equal("Assembly-CSharp", found.Project.Name);
    }

    [Fact]
    public async Task ResolvesTheDeclarationOnALine()
    {
        int line = LineOf("Assets/Scripts/Player.cs", "public void Heal(int amount)");

        SymbolResolution.Found found = Assert.IsType<SymbolResolution.Found>(
            await ResolveAsync(new SymbolQuery(File: "Assets/Scripts/Player.cs", Line: line)));

        Assert.Equal("M:Game.Player.Heal(System.Int32)", SymbolFormat.GetDocumentationId(found.Symbol));
    }

    [Fact]
    public async Task ExplainsBadPositions()
    {
        Assert.Contains("does not exist", Message(await ResolveAsync(SymbolQuery.ByPosition("Assets/Missing.cs", 1, 1))), StringComparison.Ordinal);
        Assert.Contains("line 999 does not exist", Message(await ResolveAsync(SymbolQuery.ByPosition("Assets/Scripts/Player.cs", 999, 1))), StringComparison.Ordinal);
        Assert.Contains("Nothing is declared", Message(await ResolveAsync(new SymbolQuery(File: "Assets/Scripts/Player.cs", Line: 1))), StringComparison.Ordinal);

        _fixture.WriteText("Assets/Notes/Readme.cs.txt", "text");
        Assert.Contains("not part of any loaded project", Message(await ResolveAsync(SymbolQuery.ByPosition("Assets/Notes/Readme.cs.txt", 1, 1))), StringComparison.Ordinal);
    }

    [Fact]
    public async Task DescribesSymbolsCompactly()
    {
        SymbolResolution.Found found = Assert.IsType<SymbolResolution.Found>(await ResolveAsync(SymbolQuery.ByName("Player.TakeDamage(int, string)")));

        Assert.Equal("method", SymbolFormat.GetKind(found.Symbol));
        Assert.Equal("Game.Player.TakeDamage", SymbolFormat.GetQualifiedName(found.Symbol));
        Assert.Contains("TakeDamage(int amount, string source)", SymbolFormat.GetSignature(found.Symbol), StringComparison.Ordinal);
        Assert.Matches(@"^Assets/Scripts/Player\.cs:\d+:\d+$", SymbolFormat.GetLocation(found.Symbol, _session));
    }

    private static string Message(SymbolResolution resolution) => Assert.IsType<SymbolResolution.NotFound>(resolution).Message;

    private int LineOf(string relativePath, string text) =>
        Array.FindIndex(_fixture.ReadText(relativePath).Split('\n'), l => l.Contains(text, StringComparison.Ordinal)) + 1;

    private Task<SymbolResolution> ResolveAsync(SymbolQuery query) =>
        new SymbolResolver(_session).ResolveAsync(_session.CurrentSolution, query, TestContext.Current.CancellationToken);
}
