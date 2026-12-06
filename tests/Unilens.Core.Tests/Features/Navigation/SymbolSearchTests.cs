using static Unilens.Tests.Features.Navigation.NavigationText;

namespace Unilens.Tests.Features.Navigation;

public sealed class SymbolSearchTests(NavigationProjectFixture nav, BasicNavigationFixture basic)
    : IClassFixture<NavigationProjectFixture>, IClassFixture<BasicNavigationFixture>
{
    [Fact]
    public async Task ListsExactMatchesFirstWithKindNameAndLocation()
    {
        string text = await basic.Search.FindAsync(await basic.SolutionAsync(), "TakeDamage", null, 50, false, Token);

        string[] lines = Lines(text);
        Assert.Equal("3 declarations match 'TakeDamage' (source projects):", lines[0]);
        Assert.Contains("method  void Player.TakeDamage(int amount)  Assets/Scripts/Player.cs:52:21", lines);
        Assert.Contains("method  void IDamageable.TakeDamage(int amount)  Assets/Game/Core/IDamageable.cs:7:14", lines);
    }

    [Theory]
    [InlineData("BLoop", "class  Nav.Battle.BattleLoop  Assets/Scripts/Battle/BattleLoop.cs:9:18")]
    [InlineData("TaHi", "method  void Unit.TakeHit(int damage)  Assets/Scripts/Units/Unit.cs:18:29")]
    [InlineData("battle", "class  Nav.Battle.BattleLoop  Assets/Scripts/Battle/BattleLoop.cs:9:18")]
    [InlineData("Movable", "interface  Nav.Units.IMovable  Assets/Scripts/Units/IMovable.cs:4:22")]
    public async Task MatchesPrefixesCamelHumpsAndParts(string query, string expected)
    {
        string text = await nav.Search.FindAsync(await nav.SolutionAsync(), query, null, 50, false, Token);

        Assert.Contains(expected, Lines(text));
    }

    [Fact]
    public async Task PutsBetterMatchesFirst()
    {
        string text = await nav.Search.FindAsync(await nav.SolutionAsync(), "Unit", null, 50, false, Token);

        string[] lines = Lines(text);
        Assert.Equal("class  Nav.Units.Unit  Assets/Scripts/Units/Unit.cs:7:35", lines[1]);
        Assert.Equal("field  List<Unit> BattleLoop.units  Assets/Scripts/Battle/BattleLoop.cs:12:37", lines[2]);
    }

    [Fact]
    public async Task NarrowsMembersByTheirType()
    {
        string text = await basic.Search.FindAsync(await basic.SolutionAsync(), "Player.TakeD", null, 50, false, Token);

        string[] lines = Lines(text);
        Assert.Equal("2 declarations match 'Player.TakeD' (source projects):", lines[0]);
        Assert.DoesNotContain(lines, l => l.Contains("IDamageable", StringComparison.Ordinal));
    }

    [Fact]
    public async Task FiltersByKind()
    {
        string text = await basic.Search.FindAsync(await basic.SolutionAsync(), "Health", "property", 50, false, Token);

        string[] lines = Lines(text);
        Assert.All(lines.Skip(1), l => Assert.StartsWith("property  ", l, StringComparison.Ordinal));
        Assert.Contains("property  int Player.Health { get; }  Assets/Scripts/Player.cs:31:20", lines);
    }

    [Fact]
    public async Task ListsASymbolOfALinkedFileOnce()
    {
        string text = await nav.Search.FindAsync(await nav.SolutionAsync(), "Twice", null, 50, false, Token);

        Assert.Equal(["1 declaration matches 'Twice' (source projects):", "method  int Linked.Twice(int value)  Assets/Shared/Linked.cs:5:27"], Lines(text));
    }

    [Fact]
    public async Task SearchesPackagesAndAssembliesOnlyWhenAsked()
    {
        string withoutPackages = await nav.Search.FindAsync(await nav.SolutionAsync(), "Clamp", null, 50, false, Token);
        string withPackages = await nav.Search.FindAsync(await nav.SolutionAsync(), "Clamp", null, 50, true, Token);
        string engineType = await nav.Search.FindAsync(await nav.SolutionAsync(), "MonoBeh", "type", 50, true, Token);

        Assert.Equal("No declarations match 'Clamp' in source projects; set includePackages to search packages and assemblies too.", withoutPackages);
        Assert.Contains("method  int Geometry.Clamp(int value, int min, int max)  Nav.Tools (metadata)", Lines(withPackages));
        Assert.Contains("method  float Geometry.Clamp(float value, float min, float max)  Nav.Tools (metadata)", Lines(withPackages));
        Assert.Contains("class  UnityEngine.MonoBehaviour  UnityEngine (metadata)", Lines(engineType));
    }

    [Fact]
    public async Task SearchesEngineMembersThroughTheirType()
    {
        string text = await nav.Search.FindAsync(await nav.SolutionAsync(), "Mathf.Ma", null, 50, true, Token);

        Assert.Contains("method  int Mathf.Max(int a, int b)  UnityEngine (metadata)", Lines(text));
    }

    [Fact]
    public async Task CutsTheListAtTheLimit()
    {
        string text = await basic.Search.FindAsync(await basic.SolutionAsync(), "a", null, 3, false, Token);

        string[] lines = Lines(text);
        Assert.Equal(5, lines.Length);
        Assert.Matches(@"^… and \d+ more$", lines[^1]);
    }

    [Theory]
    [InlineData("", null, "Give a name to search for")]
    [InlineData("Player", "widget", "Unknown kind 'widget'")]
    [InlineData("Player", "constructor", "find_symbol lists types and members, not constructors")]
    public async Task ExplainsBadInput(string query, string? kind, string expected)
    {
        string text = await basic.Search.FindAsync(await basic.SolutionAsync(), query, kind, 50, false, Token);

        Assert.StartsWith(expected, text, StringComparison.Ordinal);
    }
}
