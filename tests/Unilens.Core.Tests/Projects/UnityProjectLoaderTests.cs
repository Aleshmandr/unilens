using Unilens.Projects;
using Unilens.Tests.Infrastructure;

namespace Unilens.Tests.Projects;

public sealed class UnityProjectLoaderTests : IDisposable
{
    private readonly FixtureProject _fixture = FixtureProject.Create();

    public void Dispose() => _fixture.Dispose();

    [Fact]
    public void ClassifiesSourceAndPackageProjects()
    {
        ProjectModel model = Load();

        Assert.Equal(
            ["Assembly-CSharp", "Assembly-CSharp-Editor", "Assembly-CSharp-Editor-firstpass", "Assembly-CSharp-firstpass", "Game.Core"],
            model.Projects.Where(p => p.Kind == ProjectKind.Source).Select(p => p.Name).Order(StringComparer.Ordinal));
        ProjectSpec tools = Assert.Single(model.Projects, p => p.Kind == ProjectKind.Package);
        Assert.Equal("Example.Tools", tools.Name);
        Assert.Equal(ProjectLoadMode.Assembly, tools.LoadMode);
        Assert.Equal(_fixture.GetPath("Library/ScriptAssemblies/Example.Tools.dll"), tools.AssemblyPath);
        Assert.Equal(_fixture.GetPath("BasicProject.sln"), model.SolutionPath);
    }

    [Fact]
    public void ReportsSkippedProjectsWithReasons()
    {
        ProjectModel model = Load();

        Dictionary<string, string> skipped = model.SkippedProjects.ToDictionary(s => s.Name, s => s.Reason);
        Assert.Equal("test copy of Assembly-CSharp-firstpass", skipped["Assembly-CSharp-firstpass-testable"]);
        Assert.Equal("package not used by any source project", skipped["Example.Unused"]);
        Assert.Equal("listed in the solution, but the project file does not exist", skipped["Listed.But.Missing"]);
        Assert.DoesNotContain("Old.Leftovers", skipped.Keys);
        Assert.Null(model.FindProject("Old.Leftovers"));
    }

    [Fact]
    public void ReadsProjectSettingsFromTheDebugConfiguration()
    {
        ProjectSpec project = Load().FindProject("Assembly-CSharp")!;

        Assert.Equal("Assembly-CSharp", project.AssemblyName);
        Assert.Equal("9.0", project.LangVersion);
        Assert.Contains("UNITY_EDITOR", project.Defines);
        Assert.DoesNotContain("RELEASE_ONLY", project.Defines);
        Assert.Equal(["CS0169", "CS0649"], project.NoWarn);
        Assert.False(project.AllowUnsafe);
    }

    [Fact]
    public void ResolvesReferencesBetweenProjects()
    {
        ProjectModel model = Load();
        ProjectSpec project = model.FindProject("Assembly-CSharp")!;

        Assert.Equal(["Assembly-CSharp-firstpass", "Game.Core"], project.ProjectReferences.Order(StringComparer.Ordinal));
        Assert.Contains(_fixture.GetPath("Library/ScriptAssemblies/Example.Tools.dll"), project.MetadataReferences);
        Assert.Contains(_fixture.GetPath("Library/UnityStubs/UnityEngine.dll"), project.MetadataReferences);
        Assert.Equal([_fixture.GetPath("Library/PackageCache/com.unity.missing@1.0.0/Plugins/Missing.dll")], model.MissingReferences);
    }

    [Fact]
    public void ListsDocumentsWithBackslashPathsResolved()
    {
        ProjectSpec project = Load().FindProject("Assembly-CSharp")!;

        Assert.Contains(_fixture.GetPath("Assets/Scripts/Abilities/Abilities.cs"), project.Documents);
        Assert.Equal(6, project.Documents.Length);
    }

    [Fact]
    public void PlacesFilesMissingFromTheProjectFilesByUnityRules()
    {
        ProjectSpec project = Load().FindProject("Assembly-CSharp")!;

        Assert.Equal([_fixture.GetPath("Assets/Scripts/Generated/NotInProject.cs")], project.UnlistedDocuments);
        Assert.Contains(_fixture.GetPath("Assets/Scripts/Generated/NotInProject.cs"), project.Documents);
    }

    [Fact]
    public void LoadsPackagesFromSourcesWhenConfigured()
    {
        UnilensConfiguration configuration = UnilensConfiguration.Default with { Packages = new PackageSettings(LoadAsSource: true) };

        ProjectSpec tools = Load(configuration).FindProject("Example.Tools")!;

        Assert.Equal(ProjectKind.Package, tools.Kind);
        Assert.Equal(ProjectLoadMode.Sources, tools.LoadMode);
        Assert.Equal([_fixture.GetPath("Library/PackageCache/com.example.tools@1.0.0/Runtime/MathTools.cs")], tools.Documents);
        Assert.Contains("Example.Tools", Load(configuration).FindProject("Assembly-CSharp")!.ProjectReferences);
    }

    [Fact]
    public void LoadsAPackageFromSourcesWhenUnityHasNotCompiledIt()
    {
        File.Delete(_fixture.GetPath("Library/ScriptAssemblies/Example.Tools.dll"));

        ProjectModel model = Load();

        Assert.Equal(ProjectLoadMode.Sources, model.FindProject("Example.Tools")!.LoadMode);
        Assert.Contains("Example.Tools", model.FindProject("Assembly-CSharp")!.ProjectReferences);
    }

    [Fact]
    public void FindsEditorConfigAndAssemblyDefinitions()
    {
        ProjectModel model = Load();

        Assert.Equal([_fixture.GetPath(".editorconfig")], model.EditorConfigFiles);
        AssemblyDefinitionFile definition = Assert.Single(model.AssemblyDefinitions);
        Assert.Equal("Game.Core", definition.Name);
        Assert.Equal("3a4b5c6d7e8f90a1b2c3d4e5f6071829", definition.Guid);
    }

    [Fact]
    public void ReadsProjectFilesWithoutASolution()
    {
        File.Delete(_fixture.GetPath("BasicProject.sln"));

        ProjectModel model = Load();

        Assert.Null(model.SolutionPath);
        Assert.NotNull(model.FindProject("Assembly-CSharp"));
        Assert.NotNull(model.FindProject("Old.Leftovers"));
    }

    [Theory]
    [InlineData("0169", "CS0169")]
    [InlineData("649", "CS0649")]
    [InlineData("CS0414", "CS0414")]
    [InlineData("UNT0001", "UNT0001")]
    public void NormalizesDiagnosticIds(string id, string expected) => Assert.Equal(expected, CsprojReader.NormalizeDiagnosticId(id));

    private ProjectModel Load(UnilensConfiguration? configuration = null) =>
        new UnityProjectLoader().Load(_fixture.RootPath, configuration ?? UnilensConfiguration.Default, TestContext.Current.CancellationToken);
}
