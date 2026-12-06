using Unilens.Projects;
using Unilens.Tests.Infrastructure;

namespace Unilens.Tests.Projects;

public sealed class UnityAssemblyRulesTests : IDisposable
{
    private readonly FixtureProject _fixture = FixtureProject.Create();

    public void Dispose() => _fixture.Dispose();

    [Theory]
    [InlineData("Assets/Scripts/New.cs", "Assembly-CSharp")]
    [InlineData("Assets/New.cs", "Assembly-CSharp")]
    [InlineData("Assets/Plugins/New.cs", "Assembly-CSharp-firstpass")]
    [InlineData("Assets/Standard Assets/New.cs", "Assembly-CSharp-firstpass")]
    [InlineData("Assets/Editor/New.cs", "Assembly-CSharp-Editor")]
    [InlineData("Assets/Scripts/Editor/Tools/New.cs", "Assembly-CSharp-Editor")]
    [InlineData("Assets/Plugins/Lib/Editor/New.cs", "Assembly-CSharp-Editor-firstpass")]
    [InlineData("Assets/Scripts/Plugins/New.cs", "Assembly-CSharp")]
    [InlineData("Assets/Game/Core/New.cs", "Game.Core")]
    [InlineData("Assets/Game/Core/Deep/Editor/New.cs", "Game.Core")]
    [InlineData("Assets/Game/Other.cs", "Assembly-CSharp")]
    public void PlacesScriptsLikeUnity(string relativePath, string expected) =>
        Assert.Equal(expected, CreateRules().GetAssemblyName(_fixture.GetPath(relativePath)));

    [Theory]
    [InlineData("Packages/com.local.thing/Runtime/New.cs")]
    [InlineData("Library/PackageCache/com.example.tools@1.0.0/Runtime/New.cs")]
    [InlineData("New.cs")]
    public void ReturnsNullWhereUnityCompilesNothing(string relativePath) =>
        Assert.Null(CreateRules().GetAssemblyName(_fixture.GetPath(relativePath)));

    [Fact]
    public void FollowsAssemblyReferencesByNameAndGuid()
    {
        _fixture.WriteText("Assets/Shared/ByName/Shared.asmref", """{ "reference": "Game.Core" }""");
        _fixture.WriteText("Assets/Shared/ByGuid/Shared.asmref", """{ "reference": "GUID:3a4b5c6d7e8f90a1b2c3d4e5f6071829" }""");
        _fixture.WriteText("Assets/Shared/Broken/Shared.asmref", """{ "reference": "GUID:00000000000000000000000000000000" }""");

        UnityAssemblyRules rules = CreateRules();

        Assert.Equal("Game.Core", rules.GetAssemblyName(_fixture.GetPath("Assets/Shared/ByName/A.cs")));
        Assert.Equal("Game.Core", rules.GetAssemblyName(_fixture.GetPath("Assets/Shared/ByGuid/Sub/A.cs")));
        Assert.Null(rules.GetAssemblyName(_fixture.GetPath("Assets/Shared/Broken/A.cs")));
    }

    [Fact]
    public void ReadsTheGuidOfAnAssemblyDefinitionFromItsMeta()
    {
        AssemblyDefinitionFile definition = UnityAssemblyRules.ReadDefinition(_fixture.GetPath("Assets/Game/Core/Game.Core.asmdef"))!;

        Assert.False(definition.IsReference);
        Assert.Equal("Game.Core", definition.Name);
        Assert.Equal("3a4b5c6d7e8f90a1b2c3d4e5f6071829", definition.Guid);
    }

    private UnityAssemblyRules CreateRules()
    {
        string[] definitions = [.. Directory.EnumerateFiles(_fixture.GetPath("Assets"), "*.asm*", SearchOption.AllDirectories)
            .Where(p => p.EndsWith(".asmdef", StringComparison.Ordinal) || p.EndsWith(".asmref", StringComparison.Ordinal))];
        return new UnityAssemblyRules(_fixture.RootPath, definitions.Select(UnityAssemblyRules.ReadDefinition).OfType<AssemblyDefinitionFile>());
    }
}
