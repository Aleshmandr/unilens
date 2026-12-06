using Microsoft.CodeAnalysis;
using Unilens.Features.Navigation;
using Unilens.Symbols;
using Unilens.Tests.Infrastructure;
using Unilens.Workspace;
using static Unilens.Tests.Features.Navigation.NavigationText;

namespace Unilens.Tests.Features.Navigation;

public sealed class ReferenceSearchTests(NavigationProjectFixture nav, BasicNavigationFixture basic)
    : IClassFixture<NavigationProjectFixture>, IClassFixture<BasicNavigationFixture>
{
    [Fact]
    public async Task GroupsReferencesByFileWithASummary()
    {
        string text = await basic.References.FindAsync(await basic.SolutionAsync(), SymbolQuery.ByName("Player.TakeDamage(int)"), false, 200, Token);

        Assert.Equal(
            [
                "3 references to method void Player.TakeDamage(int amount) in 2 files",
                "Assets/Scripts/Player.cs",
                "  48:13  TakeDamage(DamageMath.Scale(weapon.damage, 2));",
                "  61:13  TakeDamage(amount);",
                "Assets/Scripts/Spawner.cs",
                "  21:20  player.TakeDamage(1);",
            ],
            Lines(text));
    }

    [Fact]
    public async Task MarksWrites()
    {
        string score = await nav.References.FindAsync(await nav.SolutionAsync(), SymbolQuery.ByName("BattleLoop.Score"), false, 200, Token);
        string turn = await nav.References.FindAsync(await nav.SolutionAsync(), SymbolQuery.ByName("BattleLoop.turn"), false, 200, Token);

        string[] lines = Lines(score);
        Assert.Equal("6 references to field int BattleLoop.Score in 2 files (4 writes)", lines[0]);
        Assert.Contains("  31:13  Score += Geometry.Clamp(turn, 0, config.turns);  [write]", lines);
        Assert.Contains("  33:22  Swap(ref Score);  [write]", lines);
        Assert.Contains("  34:13  Score = Linked.Twice(Score);  [write]", lines);
        Assert.Contains("  34:34  Score = Linked.Twice(Score);", lines);
        Assert.Contains("  14:41  Debug.Log(Linked.Twice(loop.Score));", lines);
        Assert.Contains("  23:13  turn++;  [write]", Lines(turn));
        Assert.Contains("  32:23  Count(out turn);  [write]", Lines(turn));
    }

    [Fact]
    public async Task MarksEventSubscriptions()
    {
        string text = await nav.References.FindAsync(await nav.SolutionAsync(), SymbolQuery.ByName("Unit.Damaged"), false, 200, Token);

        string[] lines = Lines(text);
        Assert.Contains("  26:22  unit.Damaged += OnDamaged;  [subscribe]", lines);
        Assert.Contains("  41:22  unit.Damaged -= OnDamaged;  [unsubscribe]", lines);
        Assert.Contains("  21:13  Damaged?.Invoke(damage);", lines);
    }

    [Fact]
    public async Task MarksConstructionsAndDocumentationOfAType()
    {
        string shell = await nav.References.FindAsync(await nav.SolutionAsync(), SymbolQuery.ByName("Shell"), false, 200, Token);
        string movable = await nav.References.FindAsync(await nav.SolutionAsync(), SymbolQuery.ByName("IMovable"), false, 200, Token);

        Assert.Equal(["2 references to class Nav.Units.Shell in 1 file (1 creation)", "Assets/Scripts/Units/Tank.cs", "  9:13  Shell shell = new Shell(this);", "  9:31  Shell shell = new Shell(this);  [new]"], Lines(shell));
        Assert.Contains("  6:60  /// <summary>A unit on the battlefield, see <see cref=\"IMovable\"/>.</summary>  [doc comment]", Lines(movable));
    }

    [Fact]
    public async Task ListsTargetTypedCreationsOfATypeAndItsConstructor()
    {
        using FixtureProject fixture = FixtureProject.Create("NavigationProject");
        fixture.WriteText(
            "Assets/Scripts/Units/Armory.cs",
            """
            namespace Nav.Units
            {
                public static class Armory
                {
                    public static Shell Load(Unit owner)
                    {
                        Shell first = new(owner);
                        Keep(new(owner));
                        foreach (int round in new Rounds()) { }
                        return first;
                    }

                    private static void Keep(Shell shell) { }
                }

                public class Rounds
                {
                    public System.Collections.Generic.IEnumerator<int> GetEnumerator() { yield break; }
                }
            }
            """);
        ProjectSession session = await fixture.LoadAsync();
        ReferenceSearch references = new(session, new SymbolResolver(session));
        Solution solution = await session.GetSynchronizedSolutionAsync(null, Token);

        string constructor = await references.FindAsync(solution, SymbolQuery.ByName("Shell.Shell"), false, 200, Token);
        string type = await references.FindAsync(solution, SymbolQuery.ByName("Shell"), false, 200, Token);
        string enumerator = await references.FindAsync(solution, SymbolQuery.ByName("Rounds.GetEnumerator"), false, 200, Token);

        string[] constructorLines = Lines(constructor);
        Assert.Equal("3 references to constructor Shell.Shell(Unit owner) in 2 files", constructorLines[0]);
        Assert.Contains("  7:27  Shell first = new(owner);", constructorLines);
        Assert.Contains("  8:18  Keep(new(owner));", constructorLines);
        string[] typeLines = Lines(type);
        Assert.Contains("  7:27  Shell first = new(owner);  [new]", typeLines);
        Assert.Contains("  8:18  Keep(new(owner));  [new]", typeLines);
        Assert.StartsWith("0 references", enumerator, StringComparison.Ordinal);
    }

    [Fact]
    public async Task MarksUsesThroughRelatedMembers()
    {
        string text = await nav.References.FindAsync(await nav.SolutionAsync(), SymbolQuery.ByName("Unit.Move"), false, 200, Token);

        string[] lines = Lines(text);
        Assert.Equal("2 references to method void Unit.Move(float distance) in 2 files (1 through a related member)", lines[0]);
        Assert.Contains("  47:21  movable.Move(movable.Speed);  [via IMovable.Move]", lines);
        Assert.Contains("  28:13  Move(speed * Time.deltaTime);", lines);
    }

    [Fact]
    public async Task IncludesEveryDeclarationWhenAsked()
    {
        string text = await nav.References.FindAsync(await nav.SolutionAsync(), SymbolQuery.ByName("Unit"), true, 200, Token);

        string[] lines = Lines(text);
        Assert.Equal("7 references to class Nav.Units.Unit in 4 files (2 declarations)", lines[0]);
        Assert.Contains("  5:35  public abstract partial class Unit  [declaration]", lines);
        Assert.Contains("  7:35  public abstract partial class Unit : MonoBehaviour, IMovable  [declaration]", lines);
    }

    [Fact]
    public async Task ListsAPlaceInALinkedFileOnce()
    {
        string text = await nav.References.FindAsync(await nav.SolutionAsync(), new SymbolQuery(File: "Assets/Shared/Linked.cs", Line: 5), true, 200, Token);

        Assert.Equal(
            [
                "2 references to method int Linked.Twice(int value) in 3 files (1 declaration)",
                "Assets/Editor/BattleDebug.cs",
                "  14:30  Debug.Log(Linked.Twice(loop.Score));",
                "Assets/Scripts/Battle/BattleLoop.cs",
                "  34:28  Score = Linked.Twice(Score);",
                "Assets/Shared/Linked.cs",
                "  5:27  public static int Twice(int value) => value * 2;  [declaration]",
            ],
            Lines(text));
    }

    [Fact]
    public async Task FindsUsesOfAPackageSymbol()
    {
        string text = await nav.References.FindAsync(await nav.SolutionAsync(), SymbolQuery.ByName("Geometry.Clamp(int, int, int)"), false, 200, Token);

        Assert.Equal(["1 reference to method int Geometry.Clamp(int value, int min, int max) in 1 file", "Assets/Scripts/Battle/BattleLoop.cs", "  31:31  Score += Geometry.Clamp(turn, 0, config.turns);"], Lines(text));
    }

    [Fact]
    public async Task CutsTheListAndNamesTheRemainingFiles()
    {
        string text = await basic.References.FindAsync(await basic.SolutionAsync(), SymbolQuery.ByName("Player"), false, 2, Token);

        string[] lines = Lines(text);
        Assert.Equal("10 references to class Game.Player in 4 files", lines[0]);
        Assert.Equal(["Assets/Editor/PlayerEditor.cs", "  7:26  [CustomEditor(typeof(Player))]", "  13:13  Player player = (Player)target;"], lines[1..4]);
        Assert.Equal("… and 8 more in Assets/Editor/PlayerEditor.cs (1), Assets/Scripts/Abilities/Abilities.cs (3), Assets/Scripts/Generated/NotInProject.cs (1), Assets/Scripts/Spawner.cs (3)", lines[^1]);
    }

    [Theory]
    [InlineData("Player.Update", "Note: a Unity message; Unity calls it by name, which code references do not show.")]
    [InlineData("HealButton.Click", "Note: UnityEvent calls set up in scenes and prefabs call methods by name; check them with find_asset_references.")]
    [InlineData("Player.health", "Note: serialized by Unity as 'health'; scenes, prefabs and assets may hold its value (find_serialized_field_usages).")]
    [InlineData("Player.DisplayName", "Note: serialized by Unity as '<DisplayName>k__BackingField'; scenes, prefabs and assets may hold its value (find_serialized_field_usages).")]
    public async Task NotesWhatUnityUsesByName(string symbol, string note)
    {
        string text = await basic.References.FindAsync(await basic.SolutionAsync(), SymbolQuery.ByName(symbol), false, 200, Token);

        Assert.Equal(note, Lines(text)[^1]);
    }
}
