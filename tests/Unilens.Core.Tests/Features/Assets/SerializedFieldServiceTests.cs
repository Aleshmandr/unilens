using Unilens.Projects;
using Unilens.Tests.Infrastructure;

namespace Unilens.Tests.Features.Assets;

public sealed class SerializedFieldServiceTests
{
    [Fact]
    public async Task FindsValuesAndOverridesUnderTheCurrentAndFormerNames()
    {
        await using AssetIndexHarness harness = await AssetIndexHarness.CreateAsync();

        string result = await harness.FindFieldAsync("Turret.turnSpeed");

        Assert.Contains("is serialized as \"turnSpeed\"; [FormerlySerializedAs] \"rotationSpeed\"", result, StringComparison.Ordinal);
        Assert.Contains("4 files: 2 values, 2 prefab overrides.", result, StringComparison.Ordinal);
        Assert.Contains("Assets/Prefabs/Tank.prefab:40:3  turnSpeed: 3  [1 value]", result, StringComparison.Ordinal);
        Assert.Contains("Assets/Prefabs/TankVariant.prefab:16:7  propertyPath: turnSpeed  [1 override = 9]", result, StringComparison.Ordinal);
        Assert.Contains("Assets/Scenes/Battle.unity:56:7  propertyPath: rotationSpeed  [1 override = 12, old name rotationSpeed]", result, StringComparison.Ordinal);
        Assert.Contains("Packages/com.example.local/Runtime/LocalWidget.prefab:14:3  turnSpeed: 1  [1 value]", result, StringComparison.Ordinal);
    }

    [Fact]
    public async Task FollowsASerializableClassIntoTheFieldsThatHoldIt()
    {
        await using AssetIndexHarness harness = await AssetIndexHarness.CreateAsync();

        string result = await harness.FindFieldAsync("Ammo.damage");

        Assert.Contains("Inside Turret.ammo:", result, StringComparison.Ordinal);
        Assert.Contains("Inside Turret.spareAmmo:", result, StringComparison.Ordinal);
        Assert.Contains("propertyPath: ammo.damage  [1 override = 7]", result, StringComparison.Ordinal);
        Assert.Contains("propertyPath: 'spareAmmo.Array.data[0].damage'  [1 override = 4]", result, StringComparison.Ordinal);
        Assert.Contains("1 of 2 objects of the script have no saved value yet", result, StringComparison.Ordinal);
    }

    [Fact]
    public async Task BaseClassFieldCountsComponentsOfSubclassesAndOverridesOfAddedComponents()
    {
        await using AssetIndexHarness harness = await AssetIndexHarness.CreateAsync();

        string result = await harness.FindFieldAsync("BaseUnit.armor");

        Assert.Contains("Scripts: Drone (Assets/Scripts/Drone.cs), Tank (Assets/Scripts/Tank.cs). 3 files: 3 values, 1 prefab override.", result, StringComparison.Ordinal);
        Assert.Contains("Assets/Prefabs/TankVariant.prefab:32:7  propertyPath: armor  [1 value, 1 override = 20]", result, StringComparison.Ordinal);
        Assert.Contains("Assets/Scenes/Battle.unity:42:3  armor: 4  [1 value]", result, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ReportsSerializeReferenceFields()
    {
        await using AssetIndexHarness harness = await AssetIndexHarness.CreateAsync();

        string result = await harness.FindFieldAsync("Inventory.items");

        Assert.Contains("is serialized as \"items\", by [SerializeReference].", result, StringComparison.Ordinal);
        Assert.Contains("Assets/Data/Inventory.asset:10:3  items:  [1 value]", result, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExplainsMembersThatUnityDoesNotSerialize()
    {
        await using AssetIndexHarness harness = await AssetIndexHarness.CreateAsync();

        Assert.Contains("it is not public and has no [SerializeField]", await harness.FindFieldAsync("Turret.shots"), StringComparison.Ordinal);
        Assert.Contains("is a property with a body", await harness.FindFieldAsync("Turret.Spare"), StringComparison.Ordinal);
        Assert.Contains("is a method, not a field", await harness.FindFieldAsync("Turret.Fire"), StringComparison.Ordinal);
        Assert.Contains("Unity cannot serialize its type UnityEvent", await harness.FindFieldAsync("Turret.onFire"), StringComparison.Ordinal);
        Assert.Contains("PlainHelper is neither a Unity object nor [Serializable]", await harness.FindFieldAsync("PlainHelper.value"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task FieldOfAClassStoredBySerializeReferenceOrThroughASubclassFieldListsThatData()
    {
        await using AssetIndexHarness harness = await AssetIndexHarness.CreateAsync(prepare: fixture =>
        {
            fixture.WriteText("Assets/Scripts/Inventory.cs", fixture.ReadText("Assets/Scripts/Inventory.cs").Replace(
                "    public class Inventory",
                "    [Serializable]\n    public class BigPotion : Potion\n    {\n    }\n\n    public class Inventory",
                StringComparison.Ordinal));
            fixture.WriteText("Assets/Data/Inventory.asset", fixture.ReadText("Assets/Data/Inventory.asset") +
                "    - rid: 3\n      type: {class: BigPotion, ns: Game, asm: Assembly-CSharp}\n      data:\n        heal: 9\n");
            fixture.WriteText("Assets/Scripts/Turret.cs", fixture.ReadText("Assets/Scripts/Turret.cs")
                .Replace("        public Ammo ammo;", "        public Ammo ammo;\n        public HeavyAmmo heavyAmmo;", StringComparison.Ordinal)
                .Replace("    public class Turret", "    [Serializable]\n    public class HeavyAmmo : Ammo\n    {\n    }\n\n    public class Turret", StringComparison.Ordinal));
        });

        string heal = await harness.FindFieldAsync("Potion.heal");
        string damage = await harness.FindFieldAsync("Ammo.damage");

        Assert.Contains("No Unity script holds a Potion in a serialized field by value.", heal, StringComparison.Ordinal);
        Assert.Contains("[SerializeReference] records of Potion, BigPotion store it: 3 records in 1 file:", heal, StringComparison.Ordinal);
        Assert.Contains("Assets/Data/Inventory.asset  2\n", heal, StringComparison.Ordinal);
        Assert.Contains("Assets/Data/Inventory.asset  1 (BigPotion)", heal, StringComparison.Ordinal);
        Assert.Contains("Inside Turret.heavyAmmo:", damage, StringComparison.Ordinal);
    }

    [Fact]
    public async Task BasicProjectFieldsAndReasons()
    {
        await using AssetIndexHarness harness = await AssetIndexHarness.CreateAsync(FixtureProject.Basic);

        Assert.Contains("Assets/Scenes/Main.unity:125:7  propertyPath: health  [1 override = 250]", await harness.FindFieldAsync("Player.health"), StringComparison.Ordinal);
        Assert.Contains("Assets/Prefabs/Player.prefab:53:3  <DisplayName>k__BackingField: Hero  [1 value]", await harness.FindFieldAsync("Player.DisplayName"), StringComparison.Ordinal);
        Assert.Contains("Assets/Data/Sword.asset:17:3  tint: {r: 1, g: 0.5, b: 0, a: 1}  [1 value]", await harness.FindFieldAsync("WeaponConfig.tint"), StringComparison.Ordinal);
        Assert.Contains("it is marked [NonSerialized]", await harness.FindFieldAsync("Player.cachedValue"), StringComparison.Ordinal);
        Assert.Contains("it is readonly", await harness.FindFieldAsync("Player.Frozen"), StringComparison.Ordinal);
        Assert.Contains("is a struct, not a field", await harness.FindFieldAsync("Stats"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task NotReadyIndexAnswersWithStatusInsteadOfThrowing()
    {
        await using AssetIndexHarness harness = await AssetIndexHarness.CreateAsync(configuration: UnilensConfiguration.Parse("""{ "assets": { "enabled": false } }""", "/tmp"));

        Assert.Contains("assets.enabled is false", await harness.FindFieldAsync("Turret.turnSpeed"), StringComparison.Ordinal);
        Assert.Contains("assets.enabled is false", await harness.FindAsync("Turret"), StringComparison.Ordinal);
    }
}
