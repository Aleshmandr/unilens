using static Unilens.Tests.Features.Navigation.NavigationText;

namespace Unilens.Tests.Features.Navigation;

public sealed class FileOutlineTests(NavigationProjectFixture nav, BasicNavigationFixture basic)
    : IClassFixture<NavigationProjectFixture>, IClassFixture<BasicNavigationFixture>
{
    [Fact]
    public async Task OutlinesAComponentWithSerializedFieldsAndUnityMessages()
    {
        string text = await basic.Outline.OutlineAsync(await basic.SolutionAsync(), "Assets/Scripts/Player.cs", Token);

        string[] lines = Lines(text);
        Assert.Equal("Assets/Scripts/Player.cs: 1 type, 21 members (project Assembly-CSharp)", lines[0]);
        Assert.Equal(" 8  namespace Game", lines[1]);
        Assert.Equal("12    public class Player : MonoBehaviour, IDamageable  [MonoBehaviour]", lines[2]);
        Assert.Contains("14      private const int MaxHealth = 100", lines);
        Assert.Contains("20      private field IAbility ability  [serialized, SerializeReference]", lines);
        Assert.Contains("23      public field int cachedValue", lines);
        Assert.Contains("24      public readonly field int Frozen", lines);
        Assert.Contains("27      public event Action<int> Damaged", lines);
        Assert.Contains("29      public property string DisplayName { get; private set; }  [serialized as <DisplayName>k__BackingField]", lines);
        Assert.Contains("35      private method void Awake()  [Unity message]", lines);
        Assert.Contains("58      public method void TakeDamage(int amount, string source)", lines);
    }

    [Fact]
    public async Task OutlinesSeveralTypesInAFile()
    {
        string text = await nav.Outline.OutlineAsync(await nav.SolutionAsync(), "Assets/Scripts/Units/Tank.cs", Token);

        Assert.Equal(
            [
                "Assets/Scripts/Units/Tank.cs: 3 types, 7 members (project Assembly-CSharp)",
                " 1  namespace Nav.Units",
                " 3    public class Tank : Unit, IArmoredMovable  [MonoBehaviour]",
                " 5      public property int Armor { get; }",
                " 7      public override method void Fire()",
                "13      public override method void TakeHit(int damage)",
                "19    public sealed class HeavyTank : Tank  [MonoBehaviour]",
                "21      public override method void TakeHit(int damage)",
                "27    public class Shell",
                "29      private readonly field Unit owner",
                "31      public constructor Shell(Unit owner)",
                "36      public method void Launch()",
            ],
            Lines(text));
    }

    [Fact]
    public async Task NotesTheOtherPartsOfAPartialType()
    {
        string text = await nav.Outline.OutlineAsync(await nav.SolutionAsync(), "Assets/Scripts/Units/Unit.cs", Token);

        string[] lines = Lines(text);
        Assert.Equal(" 7    public abstract partial class Unit : MonoBehaviour, IMovable  [MonoBehaviour, partial, 1 more part in other files]", lines[2]);
        Assert.Contains("24      private partial method void OnMoved(float distance)", lines);
        Assert.Contains("16      public abstract method void Fire()", lines);
        Assert.Contains("18      public virtual method void TakeHit(int damage)", lines);
    }

    [Fact]
    public async Task InlinesEnumMembersAndMarksSerializableTypes()
    {
        string text = await basic.Outline.OutlineAsync(await basic.SolutionAsync(), "Assets/Game/Core/Stats.cs", Token);

        Assert.Equal(
            [
                "Assets/Game/Core/Stats.cs: 2 types, 2 members (project Game.Core)",
                " 3  namespace Game.Core",
                " 6    public struct Stats  [serializable]",
                " 8      public field int Armor  [serialized]",
                " 9      public field float Speed  [serialized]",
                "12    public enum Team { Red, Blue }",
            ],
            Lines(text));
    }

    [Fact]
    public async Task OmitsModifiersOfInterfaceMembers()
    {
        string text = await nav.Outline.OutlineAsync(await nav.SolutionAsync(), "Assets/Scripts/Units/IMovable.cs", Token);

        Assert.Contains(" 8      method void Move(float distance)", Lines(text));
        Assert.Contains("11    public interface IArmoredMovable : IMovable", Lines(text));
    }

    [Fact]
    public async Task NamesEveryProjectOfALinkedFileOnce()
    {
        string text = await nav.Outline.OutlineAsync(await nav.SolutionAsync(), "Assets/Shared/Linked.cs", Token);

        Assert.Equal(
            [
                "Assets/Shared/Linked.cs: 1 type, 1 member (projects Assembly-CSharp, Assembly-CSharp-Editor)",
                "1  namespace Nav.Shared",
                "3    public static class Linked",
                "5      public static method int Twice(int value)",
            ],
            Lines(text));
    }

    [Fact]
    public async Task AcceptsAnAbsolutePath()
    {
        string text = await basic.Outline.OutlineAsync(await basic.SolutionAsync(), basic.Fixture.GetPath("Assets/Scripts/Spawner.cs"), Token);

        Assert.Equal("Assets/Scripts/Spawner.cs: 1 type, 4 members (project Assembly-CSharp)", Lines(text)[0]);
    }

    [Fact]
    public async Task ExplainsFilesItCannotOutline()
    {
        Microsoft.CodeAnalysis.Solution solution = await nav.SolutionAsync();

        Assert.Equal(
            $"Assets/Nope.cs does not exist in the project root {nav.Session.RootPath} (tool paths are relative to it).",
            await nav.Outline.OutlineAsync(solution, "Assets/Nope.cs", Token));
        Assert.Equal("Assets/Nope.cs does not exist.", await nav.Outline.OutlineAsync(solution, nav.Fixture.GetPath("Assets/Nope.cs"), Token));
        Assert.Equal(
            "Library/PackageCache/com.example.nav@1.0.0/Runtime/Geometry.cs is not part of any loaded project.",
            await nav.Outline.OutlineAsync(solution, "Library/PackageCache/com.example.nav@1.0.0/Runtime/Geometry.cs", Token));
        Assert.Equal("Give the file to outline, relative to the project root or absolute.", await nav.Outline.OutlineAsync(solution, " ", Token));
    }
}
