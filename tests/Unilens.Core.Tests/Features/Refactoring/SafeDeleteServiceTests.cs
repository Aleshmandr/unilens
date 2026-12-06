using Unilens.Assets;
using Unilens.Features.Refactoring;
using Unilens.Symbols;

namespace Unilens.Tests.Features.Refactoring;

public sealed class SafeDeleteServiceTests : IDisposable
{
    private const string ShapesSource =
        "namespace Arena\n{\n    public interface IShape\n    {\n        int Area();\n    }\n\n    public class Square : IShape\n    {\n        public int Area() => 1;\n    }\n\n    public class Tile : Square\n    {\n    }\n}\n";

    internal const string SpeakerSource =
        "using UnityEngine;\n\nnamespace Arena\n{\n    public class Speaker : MonoBehaviour\n    {\n        public float Volume { get; set; }\n    }\n}\n";

    internal const string ChestSource =
        "using UnityEngine;\n\nnamespace Arena\n{\n    public class Chest : MonoBehaviour\n    {\n        private void OnChestOpened()\n        {\n        }\n    }\n}\n";

    internal const string HapticsSource =
        "namespace Arena\n{\n    public static class Haptics\n    {\n        public static void Vibrate()\n        {\n        }\n    }\n\n" +
        "    public static class HapticsCaller\n    {\n        public static void Call()\n        {\n#if UNITY_IOS\n" +
        "            Haptics.Vibrate();\n#endif\n        }\n    }\n}\n";

    private readonly RefactoringFixture _fixture = new();

    public void Dispose() => _fixture.Dispose();

    [Fact]
    public async Task RefusesAndListsCodeReferences()
    {
        await _fixture.LoadAsync();
        string before = _fixture.Project.ReadText("Assets/Scripts/Enemy.cs");

        string output = await _fixture.DeleteAsync("M:Arena.Enemy.TakeHit(System.Int32)");

        Assert.Equal(
            "Not deleted: method Arena.Enemy.TakeHit has 3 references in 2 files (uses inside its own declaration do not count). Remove them first:\n" +
            "Assets/Scripts/Enemy.cs:27:13  TakeHit(1);\n" +
            "Assets/Scripts/Enemy.cs:43:13  TakeHit(amount);\n" +
            "Assets/Scripts/EnemySpawner.cs:12:19  enemy.TakeHit(0);",
            output);
        Assert.Equal(before, _fixture.Project.ReadText("Assets/Scripts/Enemy.cs"));
    }

    [Fact]
    public async Task DeletesAMemberWithItsAttributesAndDocumentationComment()
    {
        await _fixture.LoadAsync();

        string output = await _fixture.DeleteAsync("ArenaMath.Triple");

        Assert.StartsWith("Done: delete method Arena.ArenaMath.Triple: 1 edit in 1 file.", output, StringComparison.Ordinal);
        Assert.Equal(
            "namespace Arena\n{\n    public static class ArenaMath\n    {\n        public static int Double(int value) => value * 2;\n\n" +
            "        public static int Quadruple(int value) => Double(Double(value));\n    }\n\n    public sealed class Scoreboard\n    {\n" +
            "        public int Score { get; set; }\n    }\n}",
            _fixture.ReadLf("Assets/Scripts/Helpers.cs"));
        Assert.True(_fixture.IsCrlfWithoutFinalNewline("Assets/Scripts/Helpers.cs"));
        Assert.Empty(await _fixture.ErrorsAsync());
    }

    [Fact]
    public async Task DeletesATypeAndKeepsTheOtherTypesOfItsFile()
    {
        await _fixture.LoadAsync();

        await _fixture.DeleteAsync("Scoreboard");

        Assert.EndsWith("        public static int Quadruple(int value) => Double(Double(value));\n    }\n}", _fixture.ReadLf("Assets/Scripts/Helpers.cs"), StringComparison.Ordinal);
        Assert.True(File.Exists(_fixture.Project.GetPath("Assets/Scripts/Helpers.cs.meta")));
    }

    [Fact]
    public async Task DeletesTheFileAndMetaOfATypeThatWasAlone()
    {
        await _fixture.LoadAsync();

        string output = await _fixture.DeleteAsync("Orphan");

        Assert.Equal("Done: delete class Arena.Orphan: 1 file deleted.\nAssets/Scripts/Orphan.cs: deleted with its .meta", output);
        Assert.False(File.Exists(_fixture.Project.GetPath("Assets/Scripts/Orphan.cs")));
        Assert.False(File.Exists(_fixture.Project.GetPath("Assets/Scripts/Orphan.cs.meta")));
        Assert.Empty(_fixture.Session.FindDocuments(_fixture.Session.CurrentSolution, "Assets/Scripts/Orphan.cs"));
    }

    [Fact]
    public async Task KeepsAFileWithCodeInAnInactiveBranch()
    {
        _fixture.Project.WriteText(
            "Assets/Scripts/Vibration.cs",
            "namespace Arena\n{\n    public class Vibration\n    {\n    }\n#if UNITY_IOS\n    public class IosVibration\n    {\n        public void Run() { }\n    }\n#endif\n}\n");
        await _fixture.LoadAsync();

        string output = await _fixture.DeleteAsync("Vibration");

        Assert.StartsWith("Done: delete class Arena.Vibration: 1 edit in 1 file.", output, StringComparison.Ordinal);
        Assert.Equal(
            "namespace Arena\n{\n#if UNITY_IOS\n    public class IosVibration\n    {\n        public void Run() { }\n    }\n#endif\n}",
            _fixture.ReadLf("Assets/Scripts/Vibration.cs"));
    }

    [Fact]
    public async Task PreviewWritesNothing()
    {
        await _fixture.LoadAsync();

        string output = await _fixture.DeleteAsync("Orphan", preview: true);

        Assert.Equal("Preview of delete class Arena.Orphan: 1 file deleted. Nothing was written.\nAssets/Scripts/Orphan.cs: deleted with its .meta", output);
        Assert.True(File.Exists(_fixture.Project.GetPath("Assets/Scripts/Orphan.cs")));
    }

    [Fact]
    public async Task DeletesEveryPartOfAPartialType()
    {
        await _fixture.LoadAsync();

        string output = await _fixture.DeleteAsync("Crate");

        Assert.StartsWith("Done: delete class Arena.Crate: 2 files deleted.", output, StringComparison.Ordinal);
        Assert.False(File.Exists(_fixture.Project.GetPath("Assets/Scripts/Crate.Part1.cs")));
        Assert.False(File.Exists(_fixture.Project.GetPath("Assets/Scripts/Crate.Part2.cs")));
    }

    [Fact]
    public async Task DeletesOneVariableOfAMultiVariableField()
    {
        _fixture.Project.WriteText("Assets/Scripts/Turret.cs", "using UnityEngine;\n\nnamespace Arena\n{\n    public class Turret : MonoBehaviour\n    {\n        public int ammo, range;\n    }\n}\n");
        await _fixture.LoadAsync();

        await _fixture.DeleteAsync("Turret.range");

        Assert.Contains("        public int ammo;\n", _fixture.ReadLf("Assets/Scripts/Turret.cs"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task RefusesAScriptThatAssetsUse()
    {
        _fixture.Assets.References[RefactoringFixture.EnemySpawnerGuid] = [new AssetReference("Assets/Scenes/Arena.unity", 1)];
        await _fixture.LoadAsync();

        string output = await _fixture.DeleteAsync("EnemySpawner", force: true);

        Assert.Equal(
            $"Not deleted: assets use the script of class Arena.EnemySpawner (GUID {RefactoringFixture.EnemySpawnerGuid}): Assets/Scenes/Arena.unity. Remove it from them in Unity first.",
            output);
        Assert.True(File.Exists(_fixture.Project.GetPath("Assets/Scripts/EnemySpawner.cs")));
    }

    [Fact]
    public async Task DeletesAScriptThatNoAssetUses()
    {
        await _fixture.LoadAsync();

        string output = await _fixture.DeleteAsync("EnemySpawner");

        Assert.StartsWith("Done: delete class Arena.EnemySpawner: 1 file deleted.", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RefusesAScriptWhileTheAssetIndexCannotCheckItUnlessForced()
    {
        await _fixture.LoadAsync(new NullUnityAssetIndex());

        string refused = await _fixture.DeleteAsync("EnemySpawner");
        string forced = await _fixture.DeleteAsync("EnemySpawner", force: true);

        Assert.StartsWith("Not deleted: class Arena.EnemySpawner is a Unity script, and the asset index is unavailable", refused, StringComparison.Ordinal);
        Assert.Contains("Pass force=true", refused, StringComparison.Ordinal);
        Assert.Contains("Assets were not checked", forced, StringComparison.Ordinal);
        Assert.False(File.Exists(_fixture.Project.GetPath("Assets/Scripts/EnemySpawner.cs")));
    }

    [Fact]
    public async Task RefusesASerializedFieldWithDataInAssetsUnlessForced()
    {
        _fixture.Assets.FieldData[(RefactoringFixture.EnemyGuid, "unusedCounter")] = [new SerializedFieldUsage("Assets/Prefabs/Enemy.prefab", 1, InPrefabOverrides: false)];
        await _fixture.LoadAsync();

        string refused = await _fixture.DeleteAsync("Enemy.unusedCounter");
        string forced = await _fixture.DeleteAsync("Enemy.unusedCounter", force: true);

        Assert.Equal(
            "Not deleted: field Arena.Enemy.unusedCounter has no code references, but assets hold data of the field: Assets/Prefabs/Enemy.prefab. Pass force=true to delete it anyway.",
            refused);
        Assert.Contains("Deleted although assets hold data of the field: Assets/Prefabs/Enemy.prefab.", forced, StringComparison.Ordinal);
        Assert.DoesNotContain("unusedCounter", _fixture.Project.ReadText("Assets/Scripts/Enemy.cs"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task RefusesAUnityMessageUnlessForced()
    {
        await _fixture.LoadAsync();

        string refused = await _fixture.DeleteAsync("Enemy.Update");
        string forced = await _fixture.DeleteAsync("Enemy.Update", force: true);

        Assert.Contains("Unity calls Update by name as a message", refused, StringComparison.Ordinal);
        Assert.StartsWith("Done: delete method Arena.Enemy.Update", forced, StringComparison.Ordinal);
        Assert.DoesNotContain("void Update", _fixture.Project.ReadText("Assets/Scripts/Enemy.cs"), StringComparison.Ordinal);
        Assert.Empty(await _fixture.ErrorsAsync());
    }

    [Fact]
    public async Task RefusesAMethodThatUnityEventsCall()
    {
        _fixture.Assets.Calls["OnHit"] = [new PersistentCallUsage("Assets/Scenes/Arena.unity", RefactoringFixture.EnemyGuid)];
        await _fixture.LoadAsync();

        string output = await _fixture.DeleteAsync("Enemy.OnHit");

        Assert.Contains("UnityEvents in assets call it by name: Assets/Scenes/Arena.unity", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RefusesASetterThatUnityEventsCall()
    {
        _fixture.Project.WriteText("Assets/Scripts/Speaker.cs", SpeakerSource);
        _fixture.Assets.Calls["set_Volume"] = [new PersistentCallUsage("Assets/Prefabs/Options.prefab", TargetScriptGuid: null)];
        await _fixture.LoadAsync();

        string output = await _fixture.DeleteAsync("Speaker.Volume");

        Assert.Equal(
            "Not deleted: property Arena.Speaker.Volume has no code references, but UnityEvents in assets call its setter set_Volume by name: " +
            "Assets/Prefabs/Options.prefab. Pass force=true to delete it anyway.",
            output);
    }

    [Fact]
    public async Task RefusesAFieldOfASerializableClassThatScriptsHoldDataOfUnlessForced()
    {
        _fixture.Project.WriteText(
            "Assets/Scripts/Tank.cs",
            "using System;\nusing UnityEngine;\n\nnamespace Arena\n{\n    [Serializable]\n    public class Stats\n    {\n        public int armor;\n    }\n\n" +
            "    public class Tank : MonoBehaviour\n    {\n        public Stats stats;\n    }\n}\n");
        _fixture.Project.WriteText("Assets/Scripts/Tank.cs.meta", "fileFormatVersion: 2\nguid: 6b1c0f5e2d3a4b5c6d7e8f9a0b1c2d3e\n");
        _fixture.Assets.FieldData[("6b1c0f5e2d3a4b5c6d7e8f9a0b1c2d3e", "stats.armor")] = [new SerializedFieldUsage("Assets/Prefabs/Tank.prefab", 1, InPrefabOverrides: false)];
        await _fixture.LoadAsync();

        string refused = await _fixture.DeleteAsync("Stats.armor");
        string forced = await _fixture.DeleteAsync("Stats.armor", force: true);

        Assert.Equal(
            "Not deleted: field Arena.Stats.armor has no code references, but assets hold data of the field: Assets/Prefabs/Tank.prefab. Pass force=true to delete it anyway.",
            refused);
        Assert.StartsWith("Done: delete field Arena.Stats.armor", forced, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RefusesAPrivateMethodThatAnimationEventsCall()
    {
        _fixture.Project.WriteText("Assets/Scripts/Chest.cs", ChestSource);
        _fixture.Assets.AnimationEvents["OnChestOpened"] = [new AnimationEventUsage("Assets/Animations/ChestOpen.anim", 1)];
        await _fixture.LoadAsync();

        string output = await _fixture.DeleteAsync("Chest.OnChestOpened", preview: true);

        Assert.Equal(
            "Not deleted: method Arena.Chest.OnChestOpened has no code references, but AnimationEvents call a function named OnChestOpened on the animated " +
            "GameObject (matched by name; the clips name no class): Assets/Animations/ChestOpen.anim. Pass force=true to delete it anyway.",
            output);
    }

    [Fact]
    public async Task RefusesAFieldOfAClassThatAssetsStoreBySerializeReference()
    {
        _fixture.Project.WriteText(
            "Assets/Scripts/Restrictions.cs",
            "using System;\n\nnamespace Arena\n{\n    public interface IRestriction\n    {\n    }\n\n    [Serializable]\n    public class LevelRestriction : IRestriction\n    {\n        public int requiredLevel;\n    }\n\n" +
            "    [Serializable]\n    public class PvpLevelRestriction : LevelRestriction\n    {\n    }\n}\n");
        _fixture.Assets.SerializeReferences[("PvpLevelRestriction", "Arena", "Assembly-CSharp")] = [new SerializeReferenceUsage("Assets/Data/Pvp.asset", 2)];
        await _fixture.LoadAsync();

        string output = await _fixture.DeleteAsync("LevelRestriction.requiredLevel");

        Assert.Equal(
            "Not deleted: field Arena.LevelRestriction.requiredLevel has no code references, but assets hold data of the field: Assets/Data/Pvp.asset. " +
            "Pass force=true to delete it anyway.",
            output);
    }

    [Fact]
    public async Task RefusesAnAssetModificationProcessorCallback()
    {
        _fixture.Project.WriteText(
            "Assets/Scripts/SaveHook.cs",
            "namespace Arena\n{\n    public class SaveHook : UnityEditor.AssetModificationProcessor\n    {\n        private static void OnWillCreateAsset(string path)\n        {\n        }\n    }\n}\n");
        await _fixture.LoadAsync();

        string output = await _fixture.DeleteAsync("SaveHook.OnWillCreateAsset", preview: true);

        Assert.Contains("Unity calls OnWillCreateAsset by name as a message, so it has no code references but runs", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RefusesWhatUnityRunsThroughAnAttributeOrABaseClassUnlessForced()
    {
        _fixture.Project.WriteText(
            "Assets/Scripts/Boot.cs",
            "using UnityEngine;\n\nnamespace Arena\n{\n    public static class Boot\n    {\n        [RuntimeInitializeOnLoadMethod]\n        private static void ClearRegistry()\n        {\n        }\n    }\n\n" +
            "    public static class Exporter\n    {\n        [UnityEditor.MenuItem(\"Tools/Export\")]\n        public static void Export()\n        {\n        }\n    }\n\n" +
            "    public class TextureImport : UnityEditor.AssetPostprocessor\n    {\n    }\n}\n");
        await _fixture.LoadAsync();

        string method = await _fixture.DeleteAsync("Boot.ClearRegistry");
        string type = await _fixture.DeleteAsync("Arena.Exporter");
        string postprocessor = await _fixture.DeleteAsync("TextureImport");
        string forced = await _fixture.DeleteAsync("Boot.ClearRegistry", force: true);

        Assert.Contains("but Unity calls it through [RuntimeInitializeOnLoadMethod], so it has no code references but runs", method, StringComparison.Ordinal);
        Assert.Contains("but Unity calls Export in it through [MenuItem]", type, StringComparison.Ordinal);
        Assert.Contains("but Unity finds and runs it as an AssetPostprocessor", postprocessor, StringComparison.Ordinal);
        Assert.StartsWith("Done: delete method Arena.Boot.ClearRegistry", forced, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RefusesAnEnumMemberWhoseDeletionRenumbersTheOthersUnlessForced()
    {
        _fixture.Project.WriteText(
            "Assets/Scripts/WeaponKind.cs",
            "namespace Arena\n{\n    public enum WeaponKind\n    {\n        Gun,\n        Laser,\n        Rocket,\n    }\n\n" +
            "    public enum Rank\n    {\n        Private = 1,\n        Sergeant = 2,\n    }\n}\n");
        await _fixture.LoadAsync();

        string refused = await _fixture.DeleteAsync("WeaponKind.Laser");
        string explicitValues = await _fixture.DeleteAsync("Rank.Private");
        string forced = await _fixture.DeleteAsync("WeaponKind.Laser", force: true);

        Assert.Equal(
            "Not deleted: enum member Arena.WeaponKind.Laser has no code references, but deleting it renumbers the members after it (Rocket 2 -> 1), " +
            "and Unity stores enum values in scenes, prefabs, assets and saves by number. Pass force=true to delete it anyway.",
            refused);
        Assert.StartsWith("Done: delete enum member Arena.Rank.Private", explicitValues, StringComparison.Ordinal);
        Assert.StartsWith("Done: delete enum member Arena.WeaponKind.Laser", forced, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RefusesASymbolThatCodeInAnInactiveBranchNamesUnlessForced()
    {
        _fixture.Project.WriteText("Assets/Scripts/Haptics.cs", HapticsSource);
        await _fixture.LoadAsync();

        string refused = await _fixture.DeleteAsync("Haptics.Vibrate");
        string forced = await _fixture.DeleteAsync("Haptics.Vibrate", force: true);

        Assert.Equal(
            "Not deleted: method Arena.Haptics.Vibrate has no references the compiler sees, but code in inactive #if branches (compiled under other defines, " +
            "such as a platform's) names it 1 time. Check them, or pass force=true to delete it anyway:\n" +
            "Assets/Scripts/Haptics.cs:15:21  Haptics.Vibrate();",
            refused);
        Assert.Contains("Deleted although code in inactive #if branches names it: Assets/Scripts/Haptics.cs:15:21", forced, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RefusesMembersOthersOverrideOrImplementAndBaseTypes()
    {
        _fixture.Project.WriteText("Assets/Scripts/Shapes.cs", ShapesSource);
        await _fixture.LoadAsync();

        Assert.Equal("Not deleted: method Arena.IShape.Area is overridden or implemented by method Arena.Square.Area. Delete those first.", await _fixture.DeleteAsync("IShape.Area"));
        Assert.Equal("Not deleted: method Arena.Square.Area implements method Arena.IShape.Area, which requires it.", await _fixture.DeleteAsync("Square.Area"));
        Assert.Equal("Not deleted: class Arena.Square is the base of class Arena.Tile. Change those first.", await _fixture.DeleteAsync("Square"));
    }

    [Fact]
    public async Task IgnoresUsesOfTheInterfaceMembersATypeImplements()
    {
        _fixture.Project.WriteText(
            "Assets/Scripts/Shapes.cs",
            ShapesSource.Replace(
                "    public class Tile : Square\n    {\n    }\n",
                "    public class Circle : IShape\n    {\n        public int Area() => 3;\n    }\n\n    public static class Areas\n    {\n        public static int Of(IShape shape) => shape.Area();\n    }\n",
                StringComparison.Ordinal));
        await _fixture.LoadAsync();

        string output = await _fixture.DeleteAsync("Circle");

        Assert.StartsWith("Done: delete class Arena.Circle: 1 edit in 1 file.", output, StringComparison.Ordinal);
        Assert.Contains("shape.Area()", _fixture.Project.ReadText("Assets/Scripts/Shapes.cs"), StringComparison.Ordinal);
        Assert.Empty(await _fixture.ErrorsAsync());
    }

    [Theory]
    [InlineData("MonoBehaviour", "Cannot delete class UnityEngine.MonoBehaviour: it is declared in UnityEngine (metadata)")]
    [InlineData("Arena", "Cannot delete namespace Arena: delete its types one by one.")]
    [InlineData("TakeHit", "2 symbols match.")]
    public async Task RefusesSymbolsItCannotDelete(string symbol, string expected)
    {
        await _fixture.LoadAsync();

        Assert.StartsWith(expected, await _fixture.DeleteAsync(symbol), StringComparison.Ordinal);
    }

    [Fact]
    public async Task RefusesALocal()
    {
        await _fixture.LoadAsync();

        string output = await _fixture.SafeDelete.DeleteAsync(
            await _fixture.SolutionAsync(),
            SymbolQuery.ByNameOnLine("Assets/Scripts/EnemySpawner.cs", 11, "enemy"),
            new SafeDeleteOptions(),
            RefactoringFixture.Token);

        Assert.StartsWith("Cannot delete local enemy: safe_delete removes types and members", output, StringComparison.Ordinal);
    }
}
