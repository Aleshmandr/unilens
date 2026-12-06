using Microsoft.CodeAnalysis;
using Unilens.Tests.Infrastructure;
using Unilens.Unity;
using Unilens.Workspace;

namespace Unilens.Tests.Unity;

/// <summary>Compiles the fixture once for the Unity rule tests.</summary>
public sealed class UnityCompilationFixture : IAsyncLifetime
{
    private readonly FixtureProject _fixture = FixtureProject.Create();
    private readonly Dictionary<string, Compilation> _compilations = new(StringComparer.Ordinal);

    public FixtureProject Fixture => _fixture;

    public async ValueTask InitializeAsync()
    {
        ProjectSession session = await _fixture.LoadAsync();
        foreach (Project project in session.CurrentSolution.Projects)
        {
            _compilations[project.Name] = (await project.GetCompilationAsync(TestContext.Current.CancellationToken))!;
        }
    }

    public Compilation GetCompilation(string project) => _compilations[project];

    public INamedTypeSymbol GetType(string project, string metadataName) =>
        _compilations[project].GetTypeByMetadataName(metadataName) ?? throw new InvalidOperationException($"No type {metadataName} in {project}");

    public ValueTask DisposeAsync()
    {
        _fixture.Dispose();
        return ValueTask.CompletedTask;
    }
}

public sealed class UnitySymbolsTests(UnityCompilationFixture compiled) : IClassFixture<UnityCompilationFixture>
{
    [Theory]
    [InlineData("health", "health")]
    [InlineData("weapon", "weapon")]
    [InlineData("ability", "ability")]
    [InlineData("speed", "speed")]
    [InlineData("history", "history")]
    [InlineData("cachedValue", null)]
    [InlineData("Frozen", null)]
    [InlineData("score", null)]
    [InlineData("Instances", null)]
    [InlineData("MaxHealth", null)]
    public void KnowsWhichPlayerFieldsUnitySerializes(string field, string? serializedName)
    {
        IFieldSymbol symbol = Player.GetMembers(field).OfType<IFieldSymbol>().Single();

        Assert.Equal(serializedName is not null, UnitySymbols.IsSerializedField(symbol));
        Assert.Equal(serializedName, UnitySymbols.GetSerializedName(symbol));
    }

    [Fact]
    public void NamesTheBackingFieldOfASerializedAutoProperty()
    {
        IPropertySymbol displayName = Player.GetMembers("DisplayName").OfType<IPropertySymbol>().Single();
        IPropertySymbol health = Player.GetMembers("Health").OfType<IPropertySymbol>().Single();

        Assert.Equal("<DisplayName>k__BackingField", UnitySymbols.GetSerializedName(displayName));
        Assert.NotNull(UnitySymbols.GetSerializedBackingField(displayName));
        Assert.Null(UnitySymbols.GetSerializedName(health));
    }

    [Fact]
    public void SerializesFieldsOfSerializableClassesAndUnityStructs()
    {
        Assert.True(UnitySymbols.IsSerializedField(Field("Assembly-CSharp", "Game.Dash", "distance")));
        Assert.True(UnitySymbols.IsSerializedField(Field("Assembly-CSharp", "Game.WeaponConfig", "tint")));
        Assert.True(UnitySymbols.IsSerializedField(Field("Game.Core", "Game.Core.Stats", "Armor")));
        Assert.False(UnitySymbols.IsSerializedField(Field("Game.Core", "Game.Core.Spawner", "Count")));
    }

    [Theory]
    [InlineData("curve", true)]
    [InlineData("colors", true)]
    [InlineData("curves", true)]
    [InlineData("price", false)]
    public void SerializesUnityClassesWithoutTheSerializableFlagButNotDecimal(string field, bool serialized)
    {
        INamedTypeSymbol type = Compile("Assembly-CSharp", """
            using System.Collections.Generic;
            using UnityEngine;

            public class Water : MonoBehaviour
            {
                [SerializeField] private AnimationCurve curve;
                public Gradient colors;
                public List<AnimationCurve> curves;
                public decimal price;
            }
            """).GetTypeByMetadataName("Water")!;

        Assert.Equal(serialized, UnitySymbols.IsSerializedField(type.GetMembers(field).OfType<IFieldSymbol>().Single()));
    }

    [Theory]
    [InlineData("OnWillCreateAsset", true)]
    [InlineData("OnWillSaveAssets", true)]
    [InlineData("Helper", false)]
    [InlineData("OnWizardCreate", true)]
    [InlineData("OnWizardOtherButton", true)]
    [InlineData("OnGUI", true)]
    [InlineData("Create", false)]
    public void RecognizesAssetModificationProcessorAndScriptableWizardCallbacks(string method, bool expected)
    {
        Compilation compilation = Compile("Assembly-CSharp-Editor", """
            using UnityEditor;

            public class Processor : AssetModificationProcessor
            {
                private static void OnWillCreateAsset(string path) { }
                private static string[] OnWillSaveAssets(string[] paths) => paths;
                private static void Helper() { }
            }

            public class Wizard : ScriptableWizard
            {
                private void OnWizardCreate() { }
                private void OnWizardOtherButton() { }
                private void OnGUI() { }
                private void Create() { }
            }
            """);
        IMethodSymbol symbol = compilation.GetTypeByMetadataName("Processor")!.GetMembers(method).Concat(compilation.GetTypeByMetadataName("Wizard")!.GetMembers(method))
            .OfType<IMethodSymbol>().Single();

        Assert.Equal(expected, UnitySymbols.IsUnityMessage(symbol));
        Assert.Equal(expected, UnitySymbols.IsMessage(symbol.ContainingType, method, symbol.IsStatic));
    }

    [Theory]
    [InlineData("Assembly-CSharp", "Game.Player", "Awake", true)]
    [InlineData("Assembly-CSharp", "Game.Player", "Update", true)]
    [InlineData("Assembly-CSharp", "Game.Player", "OnTriggerEnter", true)]
    [InlineData("Assembly-CSharp", "Game.Player", "Heal", false)]
    [InlineData("Assembly-CSharp", "Game.Spawner", "Start", true)]
    [InlineData("Assembly-CSharp", "Game.WeaponConfig", "OnValidate", true)]
    [InlineData("Assembly-CSharp", "Game.WeaponConfig", "Describe", false)]
    [InlineData("Assembly-CSharp-Editor", "GameEditor.PlayerEditor", "OnSceneGUI", true)]
    [InlineData("Assembly-CSharp-Editor", "GameEditor.PlayerEditor", "OnInspectorGUI", false)]
    [InlineData("Assembly-CSharp-Editor", "GameEditor.PlayerEditor", "HealSelected", false)]
    [InlineData("Assembly-CSharp-Editor", "GameEditor.TextureImportRules", "OnPreprocessTexture", true)]
    [InlineData("Assembly-CSharp-Editor", "GameEditor.TextureImportRules", "OnPostprocessAllAssets", true)]
    [InlineData("Assembly-CSharp", "Game.Dash", "Use", false)]
    public void RecognizesUnityMessages(string project, string type, string method, bool expected)
    {
        IMethodSymbol symbol = compiled.GetType(project, type).GetMembers(method).OfType<IMethodSymbol>().First();

        Assert.Equal(expected, UnitySymbols.IsUnityMessage(symbol));
    }

    [Fact]
    public void ClassifiesUnityTypes()
    {
        INamedTypeSymbol spawner = compiled.GetType("Assembly-CSharp", "Game.Spawner");
        INamedTypeSymbol weapon = compiled.GetType("Assembly-CSharp", "Game.WeaponConfig");
        INamedTypeSymbol editor = compiled.GetType("Assembly-CSharp-Editor", "GameEditor.PlayerEditor");

        Assert.True(UnitySymbols.IsMonoBehaviour(Player));
        Assert.True(UnitySymbols.IsComponent(spawner));
        Assert.True(UnitySymbols.IsUnityObject(weapon));
        Assert.True(UnitySymbols.IsScriptableObject(weapon));
        Assert.False(UnitySymbols.IsMonoBehaviour(weapon));
        Assert.True(UnitySymbols.IsEditorType(editor));
        Assert.False(UnitySymbols.IsEditorType(Player));
        Assert.True(UnitySymbols.IsSerializableType(compiled.GetType("Assembly-CSharp", "Game.Dash")));
        Assert.False(UnitySymbols.IsSerializableType(compiled.GetType("Assembly-CSharp", "Game.IAbility")));
        Assert.True(UnitySymbols.HasAttribute(Player, "UnityEngine.RequireComponent"));
        Assert.True(UnitySymbols.HasAttribute(weapon, "UnityEngine.CreateAssetMenu"));
    }

    [Fact]
    public void ReadsScriptGuidsFromMetaFiles()
    {
        Assert.Equal("a1b2c3d4e5f60718293a4b5c6d7e8f90", UnityMetaFiles.GetScriptGuid(compiled.Fixture.GetPath("Assets/Scripts/Player.cs")));
        Assert.Null(UnityMetaFiles.GetScriptGuid(compiled.Fixture.GetPath("Assets/Scripts/Nothing.cs")));
        Assert.True(UnityMetaFiles.IsGuid("a1b2c3d4e5f60718293a4b5c6d7e8f90"));
        Assert.False(UnityMetaFiles.IsGuid("not-a-guid"));
    }

    private INamedTypeSymbol Player => compiled.GetType("Assembly-CSharp", "Game.Player");

    // The fixture's project with one more file, for rules the fixture has no example of.
    private Compilation Compile(string project, string source)
    {
        Compilation fixtureCompilation = compiled.GetCompilation(project);
        Compilation compilation = fixtureCompilation.AddSyntaxTrees(Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree.ParseText(
            source, (Microsoft.CodeAnalysis.CSharp.CSharpParseOptions)fixtureCompilation.SyntaxTrees.First().Options, cancellationToken: TestContext.Current.CancellationToken));
        Assert.Empty(compilation.GetDiagnostics(TestContext.Current.CancellationToken).Where(d => d.Severity == DiagnosticSeverity.Error));
        return compilation;
    }

    private IFieldSymbol Field(string project, string type, string name) =>
        compiled.GetType(project, type).GetMembers(name).OfType<IFieldSymbol>().Single();
}
