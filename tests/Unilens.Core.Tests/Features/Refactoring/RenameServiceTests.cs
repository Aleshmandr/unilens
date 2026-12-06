using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;
using Unilens.Assets;
using Unilens.Features.Refactoring;
using Unilens.Symbols;
using Unilens.Unity;

namespace Unilens.Tests.Features.Refactoring;

public sealed class RenameServiceTests : IDisposable
{
    private readonly RefactoringFixture _fixture = new();

    public void Dispose() => _fixture.Dispose();

    [Fact]
    public async Task RenamesAMonoBehaviourWithItsFileAndMeta()
    {
        await _fixture.LoadAsync();
        string meta = _fixture.Project.ReadText("Assets/Scripts/Enemy.cs.meta");

        string output = await _fixture.RenameAsync("Arena.Enemy", "Foe");

        Assert.StartsWith("Done: rename class Arena.Enemy to Foe: 4 edits in 2 files, 1 file renamed.", output, StringComparison.Ordinal);
        Assert.Contains("Assets/Scripts/Enemy.cs: 1 edit, renamed to Assets/Scripts/Foe.cs with its .meta (GUID kept)", output, StringComparison.Ordinal);
        Assert.False(File.Exists(_fixture.Project.GetPath("Assets/Scripts/Enemy.cs")));
        Assert.False(File.Exists(_fixture.Project.GetPath("Assets/Scripts/Enemy.cs.meta")));
        Assert.Equal(meta, _fixture.Project.ReadText("Assets/Scripts/Foe.cs.meta"));
        Assert.Contains("public class Foe : MonoBehaviour", _fixture.ReadLf("Assets/Scripts/Foe.cs"), StringComparison.Ordinal);
        Assert.Contains("public Foe prefab;", _fixture.ReadLf("Assets/Scripts/EnemySpawner.cs"), StringComparison.Ordinal);
        Assert.True(_fixture.IsCrlfWithoutFinalNewline("Assets/Scripts/Foe.cs"));
        Assert.Single(_fixture.Session.FindDocuments(_fixture.Session.CurrentSolution, "Assets/Scripts/Foe.cs"));
        Assert.Empty(await _fixture.ErrorsAsync());
    }

    [Fact]
    public async Task RenamesTheFileWhenOnlyTheCaseOfTheNameChanges()
    {
        _fixture.Project.WriteText("Assets/Scripts/Healthbar.cs", "using UnityEngine;\n\nnamespace Arena\n{\n    public class Healthbar : MonoBehaviour\n    {\n    }\n}\n");
        _fixture.Project.WriteText("Assets/Scripts/Healthbar.cs.meta", "fileFormatVersion: 2\nguid: 0a1b2c3d4e5f60718293a4b5c6d7e8f9\n");
        await _fixture.LoadAsync();

        string output = await _fixture.RenameAsync("Arena.Healthbar", "HealthBar");

        Assert.Contains("Assets/Scripts/Healthbar.cs: 1 edit, renamed to Assets/Scripts/HealthBar.cs with its .meta (GUID kept)", output, StringComparison.Ordinal);
        string[] names = [.. Directory.GetFiles(_fixture.Project.GetPath("Assets/Scripts"), "Health*").Select(Path.GetFileName).Order(StringComparer.Ordinal)!];
        Assert.Equal(["HealthBar.cs", "HealthBar.cs.meta"], names);
        Assert.Contains("public class HealthBar : MonoBehaviour", _fixture.ReadLf("Assets/Scripts/HealthBar.cs"), StringComparison.Ordinal);
        Assert.Single(_fixture.Session.FindDocuments(await _fixture.SolutionAsync(), "Assets/Scripts/HealthBar.cs"));
    }

    [Fact]
    public async Task PreviewWritesNothing()
    {
        await _fixture.LoadAsync();
        string before = _fixture.Project.ReadText("Assets/Scripts/Enemy.cs");

        string output = await _fixture.RenameAsync("Enemy", "Foe", preview: true);

        Assert.StartsWith("Preview of rename class Arena.Enemy to Foe: 4 edits in 2 files, 1 file renamed. Nothing was written.", output, StringComparison.Ordinal);
        Assert.Contains("  Assets/Scripts/EnemySpawner.cs:7:16  public Foe prefab;", output, StringComparison.Ordinal);
        Assert.Contains("  Assets/Scripts/Foe.cs:7:18  public class Foe : MonoBehaviour", output, StringComparison.Ordinal);
        Assert.Equal(before, _fixture.Project.ReadText("Assets/Scripts/Enemy.cs"));
        Assert.False(File.Exists(_fixture.Project.GetPath("Assets/Scripts/Foe.cs")));
    }

    [Fact]
    public async Task RenamesASerializedFieldWithFormerlySerializedAsAndItsUsing()
    {
        _fixture.Assets.FieldData[(RefactoringFixture.EnemyGuid, "health")] = [new SerializedFieldUsage("Assets/Prefabs/Enemy.prefab", 2, InPrefabOverrides: false)];
        await _fixture.LoadAsync();

        string output = await _fixture.RenameAsync("Enemy.health", "hitPoints");

        string text = _fixture.ReadLf("Assets/Scripts/Enemy.cs");
        Assert.StartsWith("using System;\nusing UnityEngine;\nusing UnityEngine.Serialization;\n\nnamespace Arena", text, StringComparison.Ordinal);
        Assert.Contains("        [SerializeField] [FormerlySerializedAs(\"health\")] private int hitPoints = 10;\n", text, StringComparison.Ordinal);
        Assert.Contains("public int Health => hitPoints;", text, StringComparison.Ordinal);
        Assert.Contains("Added [FormerlySerializedAs(\"health\")] and using UnityEngine.Serialization so Unity keeps the serialized data.", output, StringComparison.Ordinal);
        Assert.Contains("Assets with data of the field (1; [FormerlySerializedAs] keeps it): Assets/Prefabs/Enemy.prefab (2)", output, StringComparison.Ordinal);
        Assert.True(_fixture.IsCrlfWithoutFinalNewline("Assets/Scripts/Enemy.cs"));
        Assert.Empty(await _fixture.ErrorsAsync());
    }

    [Fact]
    public async Task AddsTheUsingOnceAndDoesNotRepeatAnExistingFormerName()
    {
        await _fixture.LoadAsync();

        await _fixture.RenameAsync("Enemy.health", "hitPoints");
        await _fixture.RenameAsync("Enemy.speed", "velocity");
        string output = await _fixture.RenameAsync("Enemy.velocity", "pace");

        string text = _fixture.ReadLf("Assets/Scripts/Enemy.cs");
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(text, "using UnityEngine.Serialization;"));
        Assert.Contains("        [FormerlySerializedAs(\"speed\")]\n        [FormerlySerializedAs(\"velocity\")]\n        public float pace = 2f;", text, StringComparison.Ordinal);
        Assert.Contains("Added [FormerlySerializedAs(\"velocity\")] so Unity keeps the serialized data.", output, StringComparison.Ordinal);
        Assert.Empty(await _fixture.ErrorsAsync());
    }

    [Fact]
    public async Task KeepsAnExistingFormerlySerializedAsForTheOldName()
    {
        string source = _fixture.Project.ReadText("Assets/Scripts/Enemy.cs").Replace(
            "using UnityEngine;", "using UnityEngine;\r\nusing UnityEngine.Serialization;", StringComparison.Ordinal).Replace(
            "public float speed = 2f;", "[FormerlySerializedAs(\"speed\")] public float speed = 2f;", StringComparison.Ordinal);
        _fixture.Project.WriteText("Assets/Scripts/Enemy.cs", source);
        await _fixture.LoadAsync();

        string output = await _fixture.RenameAsync("Enemy.speed", "velocity");

        Assert.Contains("[FormerlySerializedAs(\"speed\")] public float velocity = 2f;", _fixture.ReadLf("Assets/Scripts/Enemy.cs"), StringComparison.Ordinal);
        Assert.Contains("already has [FormerlySerializedAs(\"speed\")]", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RenamesASerializedAutoPropertyWithAFieldTargetedAttribute()
    {
        await _fixture.LoadAsync();

        string output = await _fixture.RenameAsync("Enemy.Title", "Heading");

        Assert.Contains(
            "[field: SerializeField] [field: FormerlySerializedAs(\"<Title>k__BackingField\")] public string Heading { get; private set; }",
            _fixture.ReadLf("Assets/Scripts/Enemy.cs"),
            StringComparison.Ordinal);
        Assert.Contains("Added [field: FormerlySerializedAs(\"<Title>k__BackingField\")]", output, StringComparison.Ordinal);
        Assert.Empty(await _fixture.ErrorsAsync());
    }

    [Fact]
    public async Task SplitsAMultiVariableFieldToAttributeOneVariable()
    {
        _fixture.Project.WriteText("Assets/Scripts/Turret.cs", "using UnityEngine;\n\nnamespace Arena\n{\n    public class Turret : MonoBehaviour\n    {\n        public int ammo, range;\n    }\n}\n");
        await _fixture.LoadAsync();

        await _fixture.RenameAsync("Turret.range", "reach");

        Assert.Contains("        public int ammo;\n        [FormerlySerializedAs(\"range\")]\n        public int reach;\n", _fixture.ReadLf("Assets/Scripts/Turret.cs"), StringComparison.Ordinal);
        Assert.Empty(await _fixture.ErrorsAsync());
    }

    [Fact]
    public async Task WarnsAboutUnityEventsAndStringsThatCallAMethodByName()
    {
        _fixture.Assets.Calls["OnHit"] =
        [
            new PersistentCallUsage("Assets/Scenes/Arena.unity", RefactoringFixture.EnemyGuid),
            new PersistentCallUsage("Assets/Scenes/Other.unity", "00000000000000000000000000000000"),
        ];
        _fixture.Project.WriteText("Assets/Scripts/Caller.cs", "namespace Arena\n{\n    public static class Caller\n    {\n        public const string Method = \"OnHit\";\n    }\n}\n");
        await _fixture.LoadAsync();

        string output = await _fixture.RenameAsync("Enemy.OnHit", "Hit");

        Assert.Contains("UnityEvents in assets call OnHit by name (m_MethodName) and are not changed; reassign them in Unity: Assets/Scenes/Arena.unity", output, StringComparison.Ordinal);
        Assert.DoesNotContain("Other.unity", output, StringComparison.Ordinal);
        Assert.Contains("1 string literal still say \"OnHit\"", output, StringComparison.Ordinal);
        Assert.Contains("Assets/Scripts/Caller.cs:5:", output, StringComparison.Ordinal);
        Assert.Contains("public void Hit()", _fixture.ReadLf("Assets/Scripts/Enemy.cs"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task WarnsWhenAUnityMessageIsRenamedOrAMethodBecomesOne()
    {
        await _fixture.LoadAsync();

        string fromMessage = await _fixture.RenameAsync("Enemy.Update", "Tick", preview: true);
        string toMessage = await _fixture.RenameAsync("Enemy.OnHit", "Awake", preview: true);

        Assert.Contains("Unity calls Update on Enemy by name as a message; after the rename Unity no longer calls it.", fromMessage, StringComparison.Ordinal);
        Assert.Contains("Awake is a Unity message: Unity will call the renamed method on Enemy by name.", toMessage, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RenamesASerializeReferenceTypeWithMovedFrom()
    {
        _fixture.Assets.SerializeReferences[("Loot", "Arena", "Assembly-CSharp")] = [new SerializeReferenceUsage("Assets/Prefabs/Enemy.prefab", 1)];
        await _fixture.LoadAsync();

        string output = await _fixture.RenameAsync("Loot", "Reward");

        Assert.Contains(
            "    [Serializable]\n    [UnityEngine.Scripting.APIUpdating.MovedFrom(true, sourceClassName: \"Loot\")]\n    public class Reward\n",
            _fixture.ReadLf("Assets/Scripts/Reward.cs"),
            StringComparison.Ordinal);
        Assert.Contains("Assets store Loot by [SerializeReference] (1): Assets/Prefabs/Enemy.prefab", output, StringComparison.Ordinal);
        Assert.Equal(RefactoringFixture.LootGuid, UnityMetaFiles.GetScriptGuid(_fixture.Project.GetPath("Assets/Scripts/Reward.cs")));
        Assert.Empty(await _fixture.ErrorsAsync());
    }

    [Fact]
    public async Task KeepsTheSerializeReferenceDataOfANestedTypeWhenItsOuterTypeIsRenamed()
    {
        _fixture.Project.WriteText(
            "Assets/Scripts/Weapon.cs",
            "using System;\nusing UnityEngine;\n\nnamespace Arena\n{\n    public class Weapon : MonoBehaviour\n    {\n        [SerializeReference]\n        public Effect effect;\n\n" +
            "        [Serializable]\n        public class Effect\n        {\n            public int power;\n        }\n    }\n}\n");
        _fixture.Assets.SerializeReferences[("Weapon/Effect", "Arena", "Assembly-CSharp")] = [new SerializeReferenceUsage("Assets/Prefabs/Weapon.prefab", 1)];
        await _fixture.LoadAsync();

        string output = await _fixture.RenameAsync("Arena.Weapon", "Gun");

        Assert.Contains(
            "        [Serializable]\n        [UnityEngine.Scripting.APIUpdating.MovedFrom(true, sourceClassName: \"Weapon/Effect\")]\n        public class Effect\n",
            _fixture.ReadLf("Assets/Scripts/Gun.cs"),
            StringComparison.Ordinal);
        Assert.Contains("Assets store Weapon/Effect by [SerializeReference] (1): Assets/Prefabs/Weapon.prefab", output, StringComparison.Ordinal);
        Assert.Empty(await _fixture.ErrorsAsync());
    }

    [Fact]
    public async Task WarnsAboutUnityEventsThatCallAPropertySetter()
    {
        _fixture.Project.WriteText("Assets/Scripts/Speaker.cs", SafeDeleteServiceTests.SpeakerSource);
        _fixture.Assets.Calls["set_Volume"] = [new PersistentCallUsage("Assets/Prefabs/Options.prefab", TargetScriptGuid: null)];
        await _fixture.LoadAsync();

        string output = await _fixture.RenameAsync("Speaker.Volume", "MusicVolume", preview: true);

        Assert.Contains("UnityEvents in assets call the setter set_Volume by name (m_MethodName) and are not changed; reassign them in Unity: Assets/Prefabs/Options.prefab", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task WarnsAboutAnimationEventsThatCallAPrivateMethod()
    {
        _fixture.Project.WriteText("Assets/Scripts/Chest.cs", SafeDeleteServiceTests.ChestSource);
        _fixture.Assets.AnimationEvents["OnChestOpened"] = [new AnimationEventUsage("Assets/Animations/ChestOpen.anim", 1)];
        await _fixture.LoadAsync();

        string output = await _fixture.RenameAsync("Chest.OnChestOpened", "OnOpened", preview: true);

        Assert.Contains(
            "AnimationEvents call a function named OnChestOpened by name (functionName, matched by name; the clips name no class) and are not changed; " +
            "Unity no longer finds the renamed method. Rename the events in Unity: Assets/Animations/ChestOpen.anim",
            output,
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task WarnsAboutMentionsInInactiveBranches()
    {
        _fixture.Project.WriteText("Assets/Scripts/Haptics.cs", SafeDeleteServiceTests.HapticsSource);
        await _fixture.LoadAsync();

        string output = await _fixture.RenameAsync("Haptics.Vibrate", "Buzz");

        Assert.Contains(
            "Inactive #if branches (compiled under other defines, such as a platform's) still say Vibrate (1 mention); the rename cannot see them, " +
            "so rename them by hand: Assets/Scripts/Haptics.cs:15:21",
            output,
            StringComparison.Ordinal);
        Assert.Contains("public static void Buzz()", _fixture.ReadLf("Assets/Scripts/Haptics.cs"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task WarnsWhenTheAssetIndexCannotCheckASerializeReferenceType()
    {
        await _fixture.LoadAsync(new NullUnityAssetIndex());

        string output = await _fixture.RenameAsync("Loot", "Reward", preview: true);

        Assert.Contains("Assets were not checked: the asset index is unavailable", output, StringComparison.Ordinal);
        Assert.Contains("[UnityEngine.Scripting.APIUpdating.MovedFrom(true, sourceClassName: \"Loot\")]", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task WarnsWhenAMonoBehavioursFileWillNotMatchItsName()
    {
        _fixture.Project.WriteText("Assets/Scripts/Turrets.cs", "using UnityEngine;\n\nnamespace Arena\n{\n    public class Turret : MonoBehaviour\n    {\n    }\n}\n");
        await _fixture.LoadAsync();

        string output = await _fixture.RenameAsync("Turret", "Cannon", preview: true);

        Assert.Contains("Unity needs the file of a MonoBehaviour named after the class: Assets/Scripts/Turrets.cs will not match Cannon.", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RefusesANameThatConflicts()
    {
        await _fixture.LoadAsync();
        string before = _fixture.Project.ReadText("Assets/Scripts/Enemy.cs");

        string output = await _fixture.RenameAsync("Enemy.health", "speed");

        Assert.StartsWith("Not renamed: rename field Arena.Enemy.health to speed conflicts with existing code", output, StringComparison.Ordinal);
        Assert.Contains("CS0102", output, StringComparison.Ordinal);
        Assert.Equal(before, _fixture.Project.ReadText("Assets/Scripts/Enemy.cs"));
    }

    [Fact]
    public async Task QualifiesAMemberThatARenamedLocalWouldHide()
    {
        _fixture.Project.WriteText("Assets/Scripts/Counter.cs", CounterSource);
        await _fixture.LoadAsync();

        string output = await _fixture.RenameAsync(SymbolQuery.ByNameOnLine("Assets/Scripts/Counter.cs", 9, "step"), "count", new RenameOptions());

        Assert.StartsWith("Done: rename local step to count", output, StringComparison.Ordinal);
        Assert.Contains("return this.count + count;", _fixture.ReadLf("Assets/Scripts/Counter.cs"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheBindingCheckFindsANameThatNowRefersToSomethingElse()
    {
        _fixture.Project.WriteText("Assets/Scripts/Counter.cs", CounterSource);
        await _fixture.LoadAsync();
        Solution before = await _fixture.SolutionAsync();
        Document document = Assert.Single(_fixture.Session.FindDocuments(before, "Assets/Scripts/Counter.cs"));
        Solution after = document.WithText(SourceText.From(CounterSource.Replace("step", "count", StringComparison.Ordinal))).Project.Solution;

        ImmutableArray<ChangedBinding> changed = await RenameBindingCheck.FindAsync(before, after, [document.Id], "count", RefactoringFixture.Token);

        ChangedBinding binding = Assert.Single(changed);
        Assert.Equal("F:Arena.Counter.count", binding.Before);
        Assert.Equal("local count in M:Arena.Counter.Next", binding.After);
        Assert.Equal(9, binding.Location.GetLineSpan().StartLinePosition.Line);
    }

    [Theory]
    [InlineData("MonoBehaviour", "Cannot rename class UnityEngine.MonoBehaviour: it is declared in UnityEngine (metadata)")]
    [InlineData("Arena", "Cannot rename namespace Arena:")]
    [InlineData("Nope", "No symbol named 'Nope' was found.")]
    [InlineData("TakeHit", "2 symbols match.")]
    public async Task RefusesSymbolsItCannotRename(string symbol, string expected)
    {
        await _fixture.LoadAsync();

        string output = await _fixture.RenameAsync(symbol, "Other", preview: true);

        Assert.StartsWith(expected, output, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("1st", "'1st' is not a valid C# identifier.")]
    [InlineData("class", "'class' is a C# keyword; pass '@class' to use it as a name.")]
    [InlineData("Enemy", "class Arena.Enemy is already named Enemy.")]
    public async Task ValidatesTheNewName(string newName, string expected)
    {
        await _fixture.LoadAsync();

        Assert.Equal(expected, await _fixture.RenameAsync("Arena.Enemy", newName, preview: true));
    }

    [Fact]
    public async Task RenamesAnOverloadByDocumentationId()
    {
        await _fixture.LoadAsync();

        string output = await _fixture.RenameAsync("M:Arena.Enemy.TakeHit(System.Int32,System.String)", "TakeNamedHit");

        string text = _fixture.ReadLf("Assets/Scripts/Enemy.cs");
        Assert.Contains("public void TakeNamedHit(int amount, string source)", text, StringComparison.Ordinal);
        Assert.Contains("public void TakeHit(int amount)", text, StringComparison.Ordinal);
        Assert.StartsWith("Done: rename method Arena.Enemy.TakeHit to TakeNamedHit: 1 edit in 1 file.", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RenamesAPartialTypeInEveryPartAndKeepsFilesNamedOtherwise()
    {
        await _fixture.LoadAsync();

        string output = await _fixture.RenameAsync("Crate", "Box");

        Assert.StartsWith("Done: rename class Arena.Crate to Box: 2 edits in 2 files.", output, StringComparison.Ordinal);
        Assert.Contains("public partial class Box", _fixture.ReadLf("Assets/Scripts/Crate.Part1.cs"), StringComparison.Ordinal);
        Assert.Contains("public partial class Box", _fixture.ReadLf("Assets/Scripts/Crate.Part2.cs"), StringComparison.Ordinal);
    }

    private const string CounterSource =
        "namespace Arena\n{\n    public class Counter\n    {\n        private int count;\n\n        public int Next()\n        {\n            int step = 1;\n            return count + step;\n        }\n    }\n}\n";
}
