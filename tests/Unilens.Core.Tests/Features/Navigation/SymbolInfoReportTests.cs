using Unilens.Symbols;
using static Unilens.Tests.Features.Navigation.NavigationText;

namespace Unilens.Tests.Features.Navigation;

public sealed class SymbolInfoReportTests(NavigationProjectFixture nav, BasicNavigationFixture basic)
    : IClassFixture<NavigationProjectFixture>, IClassFixture<BasicNavigationFixture>
{
    [Fact]
    public async Task DescribesAMonoBehaviourWithItsScriptGuidSerializedFieldsAndMessages()
    {
        string text = await basic.Info.DescribeAsync(await basic.SolutionAsync(), SymbolQuery.ByName("Player"), Token);

        Assert.Equal(
            [
                "class Game.Player",
                "Signature: public class Player : MonoBehaviour, IDamageable",
                "Id: T:Game.Player",
                "In: namespace Game; project Assembly-CSharp",
                "Declared at: Assets/Scripts/Player.cs:12:18",
                "Summary: The player's tank.",
                "Attributes: [RequireComponent(typeof(Collider))]",
                "Base types: UnityEngine.MonoBehaviour → UnityEngine.Behaviour → UnityEngine.Component → UnityEngine.Object",
                "Interfaces: Game.Core.IDamageable",
                "Members: 9 fields, 7 methods, 3 properties, 1 constant, 1 event",
                "Unity: MonoBehaviour; script GUID a1b2c3d4e5f60718293a4b5c6d7e8f90 (Assets/Scripts/Player.cs.meta)",
                "Serialized fields (6): health: int; weapon: WeaponConfig; ability: IAbility [SerializeReference]; speed: float; history: List<Stats>; <DisplayName>k__BackingField: string",
                "Unity messages: Awake, Update, OnTriggerEnter",
            ],
            Lines(text));
    }

    [Fact]
    public async Task ListsEveryPartOfAPartialTypeAndItsDocumentation()
    {
        string text = await nav.Info.DescribeAsync(await nav.SolutionAsync(), SymbolQuery.ByName("Unit"), Token);

        string[] lines = Lines(text);
        Assert.Equal("Signature: public abstract partial class Unit : MonoBehaviour, IMovable", lines[1]);
        Assert.Equal(["Declared in 2 parts:", "  Assets/Scripts/Units/Unit.Movement.cs:5:35", "  Assets/Scripts/Units/Unit.cs:7:35"], lines[4..7]);
        Assert.Contains("Summary: A unit on the battlefield, see IMovable.", lines);
        Assert.Contains("Unity: MonoBehaviour; script GUID 0a1b2c3d4e5f60718293a4b5c6d7e8f9 (Assets/Scripts/Units/Unit.cs.meta)", lines);
        Assert.Contains("Serialized fields (2): speed: float; health: int", lines);
        Assert.Contains("Unity messages: Update", lines);
    }

    [Fact]
    public async Task NamesTheBaseClassOfInheritedSerializedFields()
    {
        string text = await nav.Info.DescribeAsync(await nav.SolutionAsync(), SymbolQuery.ByName("Tank"), Token);

        Assert.Contains("Serialized fields (2): speed: float (from Unit); health: int (from Unit)", Lines(text));
        Assert.Contains("Interfaces: Nav.Units.IArmoredMovable, Nav.Units.IMovable", Lines(text));
    }

    [Fact]
    public async Task WarnsWhenNoFileIsNamedAfterAComponent()
    {
        string text = await nav.Info.DescribeAsync(await nav.SolutionAsync(), SymbolQuery.ByName("HeavyTank"), Token);

        Assert.Contains("Unity: MonoBehaviour; no file is named after the class, so Unity cannot attach or create it as a script", Lines(text));
    }

    [Fact]
    public async Task DescribesAScriptableObjectWithoutAMetaFile()
    {
        string text = await nav.Info.DescribeAsync(await nav.SolutionAsync(), SymbolQuery.ByName("BattleConfig"), Token);

        string[] lines = Lines(text);
        Assert.Contains("Attributes: [CreateAssetMenu(fileName = \"Battle\", menuName = \"Nav/Battle\")]", lines);
        Assert.Contains("Unity: ScriptableObject; script Assets/Scripts/Battle/BattleConfig.cs has no .meta file yet (Unity writes it on import)", lines);
        Assert.Contains("Serialized fields (3): turns: int; <Gravity>k__BackingField: float; spread: FloatRange", lines);
        Assert.Contains("Unity messages: OnValidate", lines);
    }

    [Fact]
    public async Task GivesTheSerializedKeyOfFieldsAndAutoProperties()
    {
        Microsoft.CodeAnalysis.Solution solution = await nav.SolutionAsync();
        string field = await nav.Info.DescribeAsync(solution, SymbolQuery.ByName("Unit.speed"), Token);
        string property = await nav.Info.DescribeAsync(solution, SymbolQuery.ByName("BattleConfig.Gravity"), Token);
        string runtimeOnly = await nav.Info.DescribeAsync(solution, SymbolQuery.ByName("BattleConfig.runtimeOnly"), Token);

        Assert.Equal(
            [
                "field float Unit.speed",
                "Signature: private float speed",
                "Id: F:Nav.Units.Unit.speed",
                "In: class Nav.Units.Unit; project Assembly-CSharp",
                "Declared at: Assets/Scripts/Units/Unit.cs:9:40",
                "Attributes: [SerializeField]",
                "Unity: serialized; key 'speed' in scenes, prefabs and assets",
            ],
            Lines(field));
        Assert.Contains("Attributes: [field: SerializeField]", Lines(property));
        Assert.Contains("Unity: serialized; key '<Gravity>k__BackingField' in scenes, prefabs and assets", Lines(property));
        Assert.Equal("Unity: not serialized", Lines(runtimeOnly)[^1]);
    }

    [Fact]
    public async Task SerializesAFieldWhoseSerializableTypeComesFromAPackageAssembly()
    {
        // [Serializable] is a type flag in metadata, not a custom attribute.
        string text = await nav.Info.DescribeAsync(await nav.SolutionAsync(), SymbolQuery.ByName("BattleConfig.spread"), Token);

        Assert.Equal("Unity: serialized; key 'spread' in scenes, prefabs and assets", Lines(text)[^1]);
    }

    [Fact]
    public async Task ShowsDocumentationParametersAndTheImplementedMember()
    {
        string text = await nav.Info.DescribeAsync(await nav.SolutionAsync(), SymbolQuery.ByName("Unit.Move"), Token);

        Assert.Equal(
            [
                "method void Unit.Move(float distance)",
                "Signature: public void Move(float distance)",
                "Id: M:Nav.Units.Unit.Move(System.Single)",
                "In: class Nav.Units.Unit; project Assembly-CSharp",
                "Declared at: Assets/Scripts/Units/Unit.Movement.cs:11:21",
                "Summary: Moves the unit forward by distance.",
                "  distance: How far to move.",
                "Implements: void IMovable.Move(float distance)",
            ],
            Lines(text));
    }

    [Fact]
    public async Task ShowsTheOverriddenMemberAndUnityMessages()
    {
        string takeHit = await nav.Info.DescribeAsync(await nav.SolutionAsync(), SymbolQuery.ByName("Tank.TakeHit"), Token);
        string update = await nav.Info.DescribeAsync(await nav.SolutionAsync(), SymbolQuery.ByName("Unit.Update"), Token);

        Assert.Equal("Signature: public override void TakeHit(int damage)", Lines(takeHit)[1]);
        Assert.Equal("Overrides: void Unit.TakeHit(int damage)", Lines(takeHit)[^1]);
        Assert.Equal("Unity: a message Unity calls by name", Lines(update)[^1]);
    }

    [Fact]
    public async Task NamesTheAssemblyAndPackageSourceOfAPackageSymbol()
    {
        string type = await nav.Info.DescribeAsync(await nav.SolutionAsync(), SymbolQuery.ByName("Geometry"), Token);
        string method = await nav.Info.DescribeAsync(await nav.SolutionAsync(), SymbolQuery.ByName("Geometry.Clamp(int, int, int)"), Token);

        Assert.Equal(
            [
                "class Nav.Tools.Geometry",
                "Signature: public static class Geometry",
                "Id: T:Nav.Tools.Geometry",
                "In: namespace Nav.Tools; assembly Nav.Tools (Library/ScriptAssemblies/Nav.Tools.dll)",
                "Package project Nav.Tools; source (not loaded): Library/PackageCache/com.example.nav@1.0.0/Runtime/Geometry.Extra.cs:3:33, Library/PackageCache/com.example.nav@1.0.0/Runtime/Geometry.cs:4:33",
                "Members: 2 methods, 1 constant",
            ],
            Lines(type));
        Assert.Equal(
            "Package project Nav.Tools; source (not loaded): Library/PackageCache/com.example.nav@1.0.0/Runtime/Geometry.cs:6:27",
            Lines(method)[^1]);
    }

    [Fact]
    public async Task DescribesAnEngineTypeFromItsAssembly()
    {
        string text = await nav.Info.DescribeAsync(await nav.SolutionAsync(), SymbolQuery.ByName("UnityEngine.MonoBehaviour"), Token);

        string[] lines = Lines(text);
        Assert.Equal("In: namespace UnityEngine; assembly UnityEngine (Library/UnityStubs/UnityEngine.dll)", lines[3]);
        Assert.DoesNotContain(lines, l => l.StartsWith("Serialized fields", StringComparison.Ordinal));
    }

    [Fact]
    public async Task DescribesANamespace()
    {
        string text = await nav.Info.DescribeAsync(await nav.SolutionAsync(), SymbolQuery.ByName("Nav.Units"), Token);

        Assert.Equal(["namespace Nav.Units", "Id: N:Nav.Units", "Declared in 4 places of source"], Lines(text));
    }

    [Fact]
    public async Task ReportsAnUnknownSymbol()
    {
        string text = await nav.Info.DescribeAsync(await nav.SolutionAsync(), SymbolQuery.ByName("Nothing"), Token);

        Assert.Equal("No symbol named 'Nothing' was found.", text);
    }
}
