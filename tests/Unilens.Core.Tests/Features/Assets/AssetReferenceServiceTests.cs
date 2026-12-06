using Unilens.Tests.Infrastructure;

namespace Unilens.Tests.Features.Assets;

public sealed class AssetReferenceServiceTests
{
    [Fact]
    public async Task ListsComponentsAndPrefabInstancesOfAScript()
    {
        await using AssetIndexHarness harness = await AssetIndexHarness.CreateAsync();

        string result = await harness.FindAsync("Turret");

        Assert.Contains("Game.Turret is the script Assets/Scripts/Turret.cs (guid a0000000000000000000000000000001): 2 components in 2 prefabs; 2 prefab instances in 1 prefab, 1 scene", result, StringComparison.Ordinal);
        Assert.Contains("Assets/Prefabs/Tank.prefab\n  Tank/Turret  &11400020", result, StringComparison.Ordinal);
        Assert.Contains("Packages/com.example.local/Runtime/LocalWidget.prefab\n  Widget  &11", result, StringComparison.Ordinal);
        Assert.Contains("Tank Heavy  &5000  variant of Assets/Prefabs/Tank.prefab", result, StringComparison.Ordinal);
        Assert.Contains("World/Spawn/Heavy One  &600  instance of Assets/Prefabs/TankVariant.prefab", result, StringComparison.Ordinal);
        Assert.DoesNotContain("Backup~", result, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ScriptPathTargetGivesTheSameAnswerAsTheTypeName()
    {
        await using AssetIndexHarness harness = await AssetIndexHarness.CreateAsync();

        Assert.Equal(await harness.FindAsync("Turret"), await harness.FindAsync("Assets/Scripts/Turret.cs"));
    }

    [Fact]
    public async Task ComponentAddedToAPrefabInstanceIsNamedByItsPathInTheInstance()
    {
        await using AssetIndexHarness harness = await AssetIndexHarness.CreateAsync();

        string result = await harness.FindAsync("Drone");

        Assert.Contains("2 components in 1 prefab, 1 scene", result, StringComparison.Ordinal);
        Assert.Contains("Assets/Prefabs/TankVariant.prefab\n  Tank Heavy/Turret  &5002", result, StringComparison.Ordinal);
        Assert.Contains("Assets/Scenes/Battle.unity\n  World/Drone  &11400300", result, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AbstractScriptListsTheComponentsOfItsSubclasses()
    {
        await using AssetIndexHarness harness = await AssetIndexHarness.CreateAsync();

        string result = await harness.FindAsync("BaseUnit");

        Assert.Contains("Game.BaseUnit (abstract): 2 scripts Drone, Tank: 3 components", result, StringComparison.Ordinal);
        Assert.Contains("Tank  &11400010  (Tank)", result, StringComparison.Ordinal);
        Assert.Contains("World/Drone  &11400300  (Drone)", result, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ScriptableObjectScriptListsItsAssets()
    {
        await using AssetIndexHarness harness = await AssetIndexHarness.CreateAsync();

        string result = await harness.FindAsync("Inventory");

        Assert.Contains("2 asset objects in 2 assets", result, StringComparison.Ordinal);
        Assert.Contains("Asset objects:", result, StringComparison.Ordinal);
        Assert.Contains("Assets/Data/Loadout.asset\n  Loadout  &11400000", result, StringComparison.Ordinal);
    }

    [Fact]
    public async Task GuidTargetListsReferencingFilesOfAllTextFormats()
    {
        await using AssetIndexHarness harness = await AssetIndexHarness.CreateAsync();

        string result = await harness.FindAsync("B0000000000000000000000000000007");

        Assert.Contains("Assets/Textures/Steel.png (guid b0000000000000000000000000000007): referenced by 3 files, 3 references", result, StringComparison.Ordinal);
        Assert.Contains("Assets/Materials/Steel.mat  1 reference", result, StringComparison.Ordinal);
        Assert.Contains("Assets/Shaders/Glow.shadergraph  1 reference", result, StringComparison.Ordinal);
        Assert.Contains("Assets/UI/Menu.uss  1 reference", result, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ImportSettingsAndVariantsAreMarked()
    {
        await using AssetIndexHarness harness = await AssetIndexHarness.CreateAsync();

        Assert.Contains("Assets/Models/Hull.fbx.meta  1 reference (import settings)", await harness.FindAsync("Assets/Materials/Steel.mat"), StringComparison.Ordinal);
        Assert.Contains("Assets/Prefabs/TankVariant.prefab  8 references; a variant of it", await harness.FindAsync("Assets/Prefabs/Tank.prefab"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task UsesListsResolvedBuiltInAndUnknownGuids()
    {
        await using AssetIndexHarness harness = await AssetIndexHarness.CreateAsync();

        string material = await harness.FindAsync("Assets/Materials/Steel.mat", uses: true);
        string loadout = await harness.FindAsync("Assets/Data/Loadout.asset", uses: true);
        string model = await harness.FindAsync("Assets/Models/Hull.fbx", uses: true);
        string texture = await harness.FindAsync("Assets/Textures/Steel.png", uses: true);

        Assert.Contains("uses 3 assets (3 references)", material, StringComparison.Ordinal);
        Assert.Contains("Assets/Textures/Steel.png  1", material, StringComparison.Ordinal);
        Assert.Contains("Unity built-in resources  1", material, StringComparison.Ordinal);
        Assert.Contains("1 GUID without an asset", material, StringComparison.Ordinal);
        Assert.Contains("Library/PackageCache/com.example.ui@1.0.0/Runtime/Image.cs  1", loadout, StringComparison.Ordinal);
        Assert.Contains("Import settings (.meta):\n  Assets/Materials/Steel.mat  1", model, StringComparison.Ordinal);
        Assert.Contains("is not a text-serialized asset", texture, StringComparison.Ordinal);
    }

    [Fact]
    public async Task MethodListsPersistentCallsThatTargetItsType()
    {
        await using AssetIndexHarness harness = await AssetIndexHarness.CreateAsync();

        string tank = await harness.FindAsync("Tank.Honk");
        string drone = await harness.FindAsync("Drone.Honk");

        Assert.Contains("Game.Tank.Honk: 1 persistent UnityEvent call in 1 file.", tank, StringComparison.Ordinal);
        Assert.Contains("Assets/Prefabs/Tank.prefab:54:1  Tank/Turret.onFire → Tank", tank, StringComparison.Ordinal);
        Assert.Contains("no persistent UnityEvent call (m_MethodName: Honk) targets Drone", drone, StringComparison.Ordinal);
        Assert.Contains("1 call of a method named Honk on other types.", drone, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SerializableTypeListsSerializeReferenceRecords()
    {
        await using AssetIndexHarness harness = await AssetIndexHarness.CreateAsync();

        string result = await harness.FindAsync("Potion");

        Assert.Contains("[SerializeReference] records in 1 file, 2 records:", result, StringComparison.Ordinal);
        Assert.Contains("Assets/Data/Inventory.asset  2", result, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExplainsTypesThatAssetsCannotReference()
    {
        await using AssetIndexHarness harness = await AssetIndexHarness.CreateAsync();

        Assert.Contains("is not a Unity object", await harness.FindAsync("PlainHelper"), StringComparison.Ordinal);
        Assert.Contains("only from a file named WrongName.cs", await harness.FindAsync("WrongName"), StringComparison.Ordinal);
        Assert.Contains("No symbol named 'Nope' was found.", await harness.FindAsync("Nope"), StringComparison.Ordinal);
        Assert.Contains("No asset at Assets/Nope.prefab.", await harness.FindAsync("Assets/Nope.prefab"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task FieldTargetDelegatesToSerializedFieldUsages()
    {
        await using AssetIndexHarness harness = await AssetIndexHarness.CreateAsync();

        Assert.Equal(await harness.FindFieldAsync("Turret.turnSpeed"), await harness.FindAsync("Turret.turnSpeed"));
    }

    [Fact]
    public async Task BasicProjectScriptsPersistentCallsAndAmbiguity()
    {
        await using AssetIndexHarness harness = await AssetIndexHarness.CreateAsync(FixtureProject.Basic);

        Assert.Contains("Player (Boss)  &300100000001  instance of Assets/Prefabs/Player.prefab", await harness.FindAsync("Player"), StringComparison.Ordinal);
        Assert.Contains("Assets/Scenes/Main.unity:98:1  HealButton.onClick → Player (Boss)", await harness.FindAsync("Player.Heal"), StringComparison.Ordinal);
        Assert.Contains("Assets/Data/Sword.asset\n  Sword  &11400000", await harness.FindAsync("WeaponConfig"), StringComparison.Ordinal);
        Assert.StartsWith("(Spawner is ambiguous; using the Unity class Game.Spawner. Others: T:Game.Core.Spawner)", await harness.FindAsync("Spawner"), StringComparison.Ordinal);
        Assert.Contains("no text-serialized asset refers to it", await harness.FindAsync("Assets/Scenes/Main.unity"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task LimitCutsListsAndSaysSo()
    {
        await using AssetIndexHarness harness = await AssetIndexHarness.CreateAsync();

        string result = await harness.FindAsync("b0000000000000000000000000000007", limit: 1);

        Assert.Contains("Assets/Materials/Steel.mat  1 reference", result, StringComparison.Ordinal);
        Assert.DoesNotContain("Assets/UI/Menu.uss", result, StringComparison.Ordinal);
    }

    [Fact]
    public async Task PrefabInstanceIsNamedByTheOverrideOfItsRootNotOfAChild()
    {
        await using AssetIndexHarness harness = await AssetIndexHarness.CreateAsync(prepare: fixture => fixture.WriteText("Assets/Scenes/Hangar.unity", """
            %YAML 1.1
            %TAG !u! tag:unity3d.com,2011:
            --- !u!1001 &700
            PrefabInstance:
              m_ObjectHideFlags: 0
              serializedVersion: 2
              m_Modification:
                serializedVersion: 3
                m_TransformParent: {fileID: 0}
                m_Modifications:
                - target: {fileID: 1001, guid: b0000000000000000000000000000001, type: 3}
                  propertyPath: m_Name
                  value: Wrench
                  objectReference: {fileID: 0}
                - target: {fileID: 1000, guid: b0000000000000000000000000000001, type: 3}
                  propertyPath: m_Name
                  value: "Big \u0422ank"
                  objectReference: {fileID: 0}
                m_RemovedComponents: []
              m_SourcePrefab: {fileID: 100100000, guid: b0000000000000000000000000000001, type: 3}

            """));

        string result = await harness.FindAsync("b0000000000000000000000000000001");

        Assert.Contains("Assets/Scenes/Hangar.unity  3 references; 1 instance: Big Тank", result, StringComparison.Ordinal);
        Assert.DoesNotContain("Wrench", result, StringComparison.Ordinal);
    }

    [Fact]
    public async Task PropertyListsUnityEventCallsOfItsSetterAndMethodListsAnimationEvents()
    {
        await using AssetIndexHarness harness = await AssetIndexHarness.CreateAsync(prepare: fixture =>
        {
            fixture.WriteText("Assets/Scripts/Tank.cs", """
                namespace Game
                {
                    public class Tank : BaseUnit
                    {
                        private float volume;

                        public float Volume { get => volume; set => volume = value; }

                        public void Honk()
                        {
                        }

                        private void OnStep(int foot)
                        {
                        }
                    }
                }
                """);
            fixture.WriteText("Assets/Prefabs/Options.prefab", """
                %YAML 1.1
                %TAG !u! tag:unity3d.com,2011:
                --- !u!1 &1
                GameObject:
                  m_Component:
                  - component: {fileID: 4}
                  - component: {fileID: 114}
                  m_Name: Options
                --- !u!4 &4
                Transform:
                  m_GameObject: {fileID: 1}
                  m_Children: []
                  m_Father: {fileID: 0}
                --- !u!114 &114
                MonoBehaviour:
                  m_GameObject: {fileID: 1}
                  m_Enabled: 1
                  m_Script: {fileID: 11500000, guid: a0000000000000000000000000000003, type: 3}
                  m_Name: 
                  onFire:
                    m_PersistentCalls:
                      m_Calls:
                      - m_Target: {fileID: 114}
                        m_TargetAssemblyTypeName: Game.Tank, Assembly-CSharp
                        m_MethodName: set_Volume
                        m_Mode: 4
                        m_CallState: 2

                """);
            fixture.WriteText("Assets/Animations/Walk.anim", """
                %YAML 1.1
                %TAG !u! tag:unity3d.com,2011:
                --- !u!74 &7400000
                AnimationClip:
                  m_Name: Walk
                  m_Events:
                  - time: 0.25
                    functionName: OnStep
                    data: 
                    intParameter: 0
                  - time: 0.75
                    functionName: OnStep
                    data: 
                    intParameter: 1

                """);
        });

        string volume = await harness.FindAsync("Tank.Volume");
        string step = await harness.FindAsync("Tank.OnStep");

        Assert.Contains("is a property with a body", volume, StringComparison.Ordinal);
        Assert.Contains("Its setter set_Volume: 1 persistent UnityEvent call in 1 file.", volume, StringComparison.Ordinal);
        Assert.Contains("Assets/Prefabs/Options.prefab:", volume, StringComparison.Ordinal);
        Assert.Contains("2 AnimationEvents in 1 file call a function named OnStep on the animated GameObject", step, StringComparison.Ordinal);
        Assert.Contains("Assets/Animations/Walk.anim:8:1  functionName: OnStep", step, StringComparison.Ordinal);
        Assert.Contains("Assets/Animations/Walk.anim:12:1  functionName: OnStep", step, StringComparison.Ordinal);
        Assert.Contains("No AnimationEvent (functionName: Honk) calls a function of that name.", await harness.FindAsync("Tank.Honk"), StringComparison.Ordinal);
    }
}