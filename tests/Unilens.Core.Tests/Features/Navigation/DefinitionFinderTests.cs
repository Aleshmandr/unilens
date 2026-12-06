using Unilens.Symbols;
using static Unilens.Tests.Features.Navigation.NavigationText;

namespace Unilens.Tests.Features.Navigation;

public sealed class DefinitionFinderTests(NavigationProjectFixture nav, BasicNavigationFixture basic)
    : IClassFixture<NavigationProjectFixture>, IClassFixture<BasicNavigationFixture>
{
    [Fact]
    public async Task ListsEveryPartOfAPartialType()
    {
        string text = await nav.Definitions.FindAsync(await nav.SolutionAsync(), SymbolQuery.ByName("Unit"), Token);

        Assert.Equal(
            [
                "class Nav.Units.Unit: 2 declarations (partial)",
                "Assets/Scripts/Units/Unit.Movement.cs:5:35  public abstract partial class Unit",
                "Assets/Scripts/Units/Unit.cs:7:35  public abstract partial class Unit : MonoBehaviour, IMovable",
            ],
            Lines(text));
    }

    [Fact]
    public async Task MarksBothHalvesOfAPartialMethod()
    {
        string text = await nav.Definitions.FindAsync(await nav.SolutionAsync(), SymbolQuery.ByName("Unit.OnMoved"), Token);

        string[] lines = Lines(text);
        Assert.Contains("Assets/Scripts/Units/Unit.Movement.cs:17:22  partial void OnMoved(float distance)  [implementation]", lines);
        Assert.Contains("Assets/Scripts/Units/Unit.cs:24:22  partial void OnMoved(float distance);  [partial declaration]", lines);
    }

    [Fact]
    public async Task GoesFromAUsageToItsDeclaration()
    {
        // BattleLoop.cs line 47: movable.Move(movable.Speed);
        string text = await nav.Definitions.FindAsync(await nav.SolutionAsync(), SymbolQuery.ByNameOnLine("Assets/Scripts/Battle/BattleLoop.cs", 47, "Speed"), Token);

        Assert.Equal(["property float IMovable.Speed { get; }: 1 declaration", "Assets/Scripts/Units/IMovable.cs:6:15  float Speed { get; }"], Lines(text));
    }

    [Fact]
    public async Task ResolvesTheSymbolOfALinkedFileOnce()
    {
        string text = await nav.Definitions.FindAsync(await nav.SolutionAsync(), SymbolQuery.ByName("Linked.Twice"), Token);

        Assert.Equal(["method int Linked.Twice(int value): 1 declaration", "Assets/Shared/Linked.cs:5:27  public static int Twice(int value) => value * 2;"], Lines(text));
    }

    [Fact]
    public async Task FindsThePackageSourceOfAnAssemblySymbol()
    {
        string text = await nav.Definitions.FindAsync(await nav.SolutionAsync(), SymbolQuery.ByName("Geometry.Clamp(float, float, float)"), Token);

        Assert.Equal(
            [
                "method float Geometry.Clamp(float value, float min, float max) is in assembly Nav.Tools (metadata: Library/ScriptAssemblies/Nav.Tools.dll)",
                "Source in package project Nav.Tools (read only, not loaded):",
                "Library/PackageCache/com.example.nav@1.0.0/Runtime/Geometry.cs:8:29  public static float Clamp(float value, float min, float max) => value < min ? min : value > max ? max : value;",
            ],
            Lines(text));
    }

    [Fact]
    public async Task FindsEveryPartOfAPartialPackageType()
    {
        string type = await nav.Definitions.FindAsync(await nav.SolutionAsync(), SymbolQuery.ByName("Nav.Tools.Geometry"), Token);
        string constant = await nav.Definitions.FindAsync(await nav.SolutionAsync(), SymbolQuery.ByName("Geometry.Epsilon"), Token);

        Assert.Contains("Library/PackageCache/com.example.nav@1.0.0/Runtime/Geometry.cs:4:33  public static partial class Geometry", Lines(type));
        Assert.Contains("Library/PackageCache/com.example.nav@1.0.0/Runtime/Geometry.Extra.cs:3:33  public static partial class Geometry", Lines(type));
        Assert.Contains("Library/PackageCache/com.example.nav@1.0.0/Runtime/Geometry.Extra.cs:5:28  public const float Epsilon = 0.001f;", Lines(constant));
    }

    [Fact]
    public async Task FindsThePackageSourceInTheBasicProject()
    {
        string text = await basic.Definitions.FindAsync(await basic.SolutionAsync(), SymbolQuery.ByName("MathTools.Clamp"), Token);

        Assert.EndsWith("Library/PackageCache/com.example.tools@1.0.0/Runtime/MathTools.cs:5:27  public static int Clamp(int value, int min, int max) => value < min ? min : value > max ? max : value;", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task NamesTheAssemblyOfAnEngineSymbol()
    {
        string text = await nav.Definitions.FindAsync(await nav.SolutionAsync(), SymbolQuery.ByName("UnityEngine.MonoBehaviour"), Token);

        Assert.Equal(
            [
                "class UnityEngine.MonoBehaviour is in assembly UnityEngine (metadata: Library/UnityStubs/UnityEngine.dll)",
                "No package of this project builds that assembly, so there is no source to show.",
            ],
            Lines(text));
    }

    [Fact]
    public async Task ReturnsTheResolverMessageForUnknownOrAmbiguousSymbols()
    {
        string unknown = await basic.Definitions.FindAsync(await basic.SolutionAsync(), SymbolQuery.ByName("Nope.Nothing"), Token);
        string ambiguous = await basic.Definitions.FindAsync(await basic.SolutionAsync(), SymbolQuery.ByName("Spawner"), Token);
        string outside = await basic.Definitions.FindAsync(await basic.SolutionAsync(), SymbolQuery.ByPosition("ProjectSettings/ProjectVersion.txt", 1, 1), Token);

        Assert.StartsWith("No symbol named 'Nope.Nothing' was found.", unknown, StringComparison.Ordinal);
        Assert.StartsWith("2 symbols match.", ambiguous, StringComparison.Ordinal);
        Assert.Equal("ProjectSettings/ProjectVersion.txt is not part of any loaded project.", outside);
    }
}
