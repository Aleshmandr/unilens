using Unilens.Symbols;
using static Unilens.Tests.Features.Navigation.NavigationText;

namespace Unilens.Tests.Features.Navigation;

public sealed class ImplementationSearchTests(NavigationProjectFixture nav) : IClassFixture<NavigationProjectFixture>
{
    [Fact]
    public async Task ListsImplementingTypesDirectFirstAndDerivedInterfaces()
    {
        string text = await nav.Implementations.FindAsync(await nav.SolutionAsync(), SymbolQuery.ByName("IMovable"), true, 100, Token);

        Assert.Equal(
            [
                "interface Nav.Units.IMovable  Assets/Scripts/Units/IMovable.cs:4:22",
                "Implemented by: 3 types",
                "  class Nav.Units.Unit  Assets/Scripts/Units/Unit.Movement.cs:5:35 (+1 part)",
                "  class Nav.Units.HeavyTank  Assets/Scripts/Units/Tank.cs:19:25  [indirect]",
                "  class Nav.Units.Tank  Assets/Scripts/Units/Tank.cs:3:18  [indirect]",
                "Derived interfaces: 1 type",
                "  interface Nav.Units.IArmoredMovable  Assets/Scripts/Units/IMovable.cs:11:22",
            ],
            Lines(text));
    }

    [Fact]
    public async Task KeepsOnlyDirectImplementationsWhenNotTransitive()
    {
        string text = await nav.Implementations.FindAsync(await nav.SolutionAsync(), SymbolQuery.ByName("IMovable"), false, 100, Token);

        string[] lines = Lines(text);
        Assert.Contains("Implemented by: 1 type", lines);
        Assert.DoesNotContain(lines, l => l.Contains("[indirect]", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ShowsBaseTypesInterfacesAndDerivedClassesOfAClass()
    {
        string text = await nav.Implementations.FindAsync(await nav.SolutionAsync(), SymbolQuery.ByName("Unit"), true, 100, Token);

        Assert.Equal(
            [
                "class Nav.Units.Unit  Assets/Scripts/Units/Unit.Movement.cs:5:35 (+1 part)",
                "Base types: UnityEngine.MonoBehaviour → UnityEngine.Behaviour → UnityEngine.Component → UnityEngine.Object",
                "Interfaces: Nav.Units.IMovable",
                "Derived classes: 2 types",
                "  class Nav.Units.Tank  Assets/Scripts/Units/Tank.cs:3:18",
                "  class Nav.Units.HeavyTank  Assets/Scripts/Units/Tank.cs:19:25  [indirect]",
            ],
            Lines(text));
    }

    [Fact]
    public async Task ExplainsWhyASealedOrStaticClassHasNoDerivedClasses()
    {
        string sealedText = await nav.Implementations.FindAsync(await nav.SolutionAsync(), SymbolQuery.ByName("HeavyTank"), true, 100, Token);
        string staticText = await nav.Implementations.FindAsync(await nav.SolutionAsync(), SymbolQuery.ByName("Linked"), true, 100, Token);

        Assert.Contains("Interfaces: Nav.Units.IArmoredMovable (inherited), Nav.Units.IMovable (inherited)", Lines(sealedText));
        Assert.Equal("A sealed class: nothing derives from it.", Lines(sealedText)[^1]);
        Assert.Equal("A static class: nothing derives from it.", Lines(staticText)[^1]);
    }

    [Fact]
    public async Task SaysWhenNothingDerivesFromAClass()
    {
        string text = await nav.Implementations.FindAsync(await nav.SolutionAsync(), SymbolQuery.ByName("Shell"), true, 100, Token);

        Assert.Equal(["class Nav.Units.Shell  Assets/Scripts/Units/Tank.cs:27:18", "Derived classes: none in this project's code."], Lines(text));
    }

    [Fact]
    public async Task ListsOverridesOfAVirtualMethodTransitively()
    {
        string all = await nav.Implementations.FindAsync(await nav.SolutionAsync(), SymbolQuery.ByName("Unit.TakeHit"), true, 100, Token);
        string direct = await nav.Implementations.FindAsync(await nav.SolutionAsync(), SymbolQuery.ByName("Unit.TakeHit"), false, 100, Token);

        Assert.Equal(
            [
                "method void Unit.TakeHit(int damage)  Assets/Scripts/Units/Unit.cs:18:29",
                "Overridden by: 2",
                "  void Tank.TakeHit(int damage)  Assets/Scripts/Units/Tank.cs:13:30",
                "  void HeavyTank.TakeHit(int damage)  Assets/Scripts/Units/Tank.cs:21:30  [indirect]",
            ],
            Lines(all));
        Assert.Equal(
            ["method void Unit.TakeHit(int damage)  Assets/Scripts/Units/Unit.cs:18:29", "Overridden by: 1", "  void Tank.TakeHit(int damage)  Assets/Scripts/Units/Tank.cs:13:30"],
            Lines(direct));
    }

    [Fact]
    public async Task ShowsWhatAnOverrideOverridesAndWhatAMemberImplements()
    {
        string overrideText = await nav.Implementations.FindAsync(await nav.SolutionAsync(), SymbolQuery.ByName("Tank.TakeHit"), true, 100, Token);
        string interfaceText = await nav.Implementations.FindAsync(await nav.SolutionAsync(), SymbolQuery.ByName("IMovable.Move"), true, 100, Token);
        string implementationText = await nav.Implementations.FindAsync(await nav.SolutionAsync(), SymbolQuery.ByName("Tank.Armor"), true, 100, Token);

        Assert.Contains("Overrides: void Unit.TakeHit(int damage)  Assets/Scripts/Units/Unit.cs:18:29", Lines(overrideText));
        Assert.Contains("  void HeavyTank.TakeHit(int damage)  Assets/Scripts/Units/Tank.cs:21:30", Lines(overrideText));
        Assert.Equal(["Implementations: 1", "  void Unit.Move(float distance)  Assets/Scripts/Units/Unit.Movement.cs:11:21"], Lines(interfaceText)[1..]);
        Assert.Contains("Implements: int IArmoredMovable.Armor { get; }  Assets/Scripts/Units/IMovable.cs:13:13", Lines(implementationText));
    }

    [Fact]
    public async Task ExplainsMembersThatCannotBeImplementedOrOverridden()
    {
        string method = await nav.Implementations.FindAsync(await nav.SolutionAsync(), SymbolQuery.ByName("BattleLoop.Count"), true, 100, Token);
        string field = await nav.Implementations.FindAsync(await nav.SolutionAsync(), SymbolQuery.ByName("BattleLoop.turn"), true, 100, Token);

        Assert.Equal("Not virtual, abstract or an interface member: nothing implements or overrides it.", Lines(method)[^1]);
        Assert.Equal("Implementations exist only for types and for methods, properties and events; use find_references for this symbol.", Lines(field)[^1]);
    }

    [Fact]
    public async Task FindsProjectClassesDerivingFromAnEngineTypeAndCutsTheList()
    {
        string text = await nav.Implementations.FindAsync(await nav.SolutionAsync(), SymbolQuery.ByName("UnityEngine.MonoBehaviour"), true, 1, Token);

        Assert.Equal(
            [
                "class UnityEngine.MonoBehaviour  UnityEngine (metadata)",
                "Base types: UnityEngine.Behaviour → UnityEngine.Component → UnityEngine.Object",
                "Derived classes: 4 types",
                "  class Nav.Battle.BattleLoop  Assets/Scripts/Battle/BattleLoop.cs:9:18",
                "… and 3 more",
            ],
            Lines(text));
    }
}
