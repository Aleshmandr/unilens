using Unilens.Features.Formatting;
using Unilens.Tests.Features.Refactoring;

namespace Unilens.Tests.Features.Formatting;

public sealed class OrganizeUsingsServiceTests : IDisposable
{
    private readonly RefactoringFixture _fixture = new();

    public void Dispose() => _fixture.Dispose();

    [Fact]
    public async Task RemovesUnusedUsingsKeepsCrefUsesAndSorts()
    {
        await _fixture.LoadAsync();

        string output = await OrganizeAsync(["Assets/Scripts/Usings.cs"]);

        Assert.StartsWith("Done: organize usings in 1 file: ", output, StringComparison.Ordinal);
        Assert.Contains("Unused usings removed: 3.", output, StringComparison.Ordinal);
        Assert.StartsWith(
            "// Usings sample.\nusing System.Collections.Generic;\nusing System.Text;\n\nnamespace Arena\n{\n    /// <summary>Builds names; see <see cref=\"StringBuilder\"/>.</summary>",
            _fixture.ReadLf("Assets/Scripts/Usings.cs"),
            StringComparison.Ordinal);
        Assert.True(_fixture.IsCrlfWithoutFinalNewline("Assets/Scripts/Usings.cs"));
        Assert.Empty(await _fixture.ErrorsAsync());
    }

    [Fact]
    public async Task KeepsUsingsInsideTheNamespace()
    {
        await _fixture.LoadAsync();

        await OrganizeAsync(["Assets/Scripts/Inside.cs"]);

        Assert.StartsWith(
            "namespace Arena.Inside\n{\n    using System.Collections.Generic;\n    using System.Linq;\n\n    public static class InsideNames\n",
            _fixture.ReadLf("Assets/Scripts/Inside.cs"),
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task RemovesWithoutSorting()
    {
        await _fixture.LoadAsync();

        await OrganizeAsync(["Assets/Scripts/Usings.cs"], sort: false);

        Assert.StartsWith("// Usings sample.\nusing System.Text;\nusing System.Collections.Generic;\n\nnamespace Arena", _fixture.ReadLf("Assets/Scripts/Usings.cs"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task KeepsAUsingThatInactiveCodeNeeds()
    {
        _fixture.Project.WriteText(
            "Assets/Scripts/Conditional.cs",
            "using System.Text;\nusing System.Collections.Generic;\n\nnamespace Arena\n{\n    public static class Conditional\n    {\n#if UNITY_ANDROID\n        public static StringBuilder Builder() => new StringBuilder();\n#endif\n    }\n}\n");
        await _fixture.LoadAsync();

        string output = await OrganizeAsync(["Assets/Scripts/Conditional.cs"]);

        Assert.Contains("Kept because code in an inactive #if branch may use them:\n  Assets/Scripts/Conditional.cs: System.Text", output, StringComparison.Ordinal);
        Assert.StartsWith("using System.Text;\n\nnamespace Arena", _fixture.ReadLf("Assets/Scripts/Conditional.cs"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task KeepsAUsingThatAnAttributeInInactiveCodeNeeds()
    {
        _fixture.Project.WriteText(
            "Assets/Scripts/Haptics.cs",
            "using System.Runtime.InteropServices;\n\nnamespace Arena\n{\n    public static class Haptics\n    {\n#if UNITY_IOS && !UNITY_EDITOR\n        [DllImport(\"__Internal\")]\n        private static extern void _vibrate();\n#endif\n    }\n}\n");
        await _fixture.LoadAsync();

        string output = await OrganizeAsync(["Assets/Scripts/Haptics.cs"]);

        Assert.Contains("Kept because code in an inactive #if branch may use them:\n  Assets/Scripts/Haptics.cs: System.Runtime.InteropServices", output, StringComparison.Ordinal);
        Assert.StartsWith("using System.Runtime.InteropServices;\n", _fixture.ReadLf("Assets/Scripts/Haptics.cs"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task KeepsBlankLineGroups()
    {
        _fixture.Project.WriteText(
            "Assets/Scripts/Grouped.cs",
            "using UnityEngine;\n\nusing System;\nusing System.Collections.Generic;\n\nnamespace Arena\n{\n    public class Grouped : MonoBehaviour\n    {\n        public List<Action> actions;\n    }\n}\n");
        await _fixture.LoadAsync();

        await OrganizeAsync(["Assets/Scripts/Grouped.cs"]);

        Assert.StartsWith("using System;\nusing System.Collections.Generic;\n\nusing UnityEngine;\n\nnamespace Arena", _fixture.ReadLf("Assets/Scripts/Grouped.cs"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task FollowsTheEditorConfigSortOrder()
    {
        _fixture.Project.WriteText("Assets/Plain/.editorconfig", "[*.cs]\ndotnet_sort_system_directives_first = false\n");
        _fixture.Project.WriteText(
            "Assets/Plain/Sample.cs",
            "using System;\nusing Arena;\n\nnamespace Plain\n{\n    public class Sample\n    {\n        public Action<Enemy> OnEnemy;\n    }\n}\n");
        await _fixture.LoadAsync();

        await OrganizeAsync(["Assets/Plain/Sample.cs"]);

        Assert.StartsWith("using Arena;\nusing System;\n\nnamespace Plain", _fixture.Project.ReadText("Assets/Plain/Sample.cs"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task PreviewsAWholeProjectWithoutWriting()
    {
        await _fixture.LoadAsync();
        string before = _fixture.Project.ReadText("Assets/Scripts/Usings.cs");

        string output = await OrganizeAsync([], project: "Assembly-CSharp", preview: true);

        Assert.StartsWith("Preview of organize usings in 12 files: ", output, StringComparison.Ordinal);
        Assert.Contains("Nothing was written.", output, StringComparison.Ordinal);
        Assert.Contains("Assets/Scripts/Usings.cs: ", output, StringComparison.Ordinal);
        Assert.Contains("Assets/Scripts/Inside.cs: ", output, StringComparison.Ordinal);
        Assert.Equal(before, _fixture.Project.ReadText("Assets/Scripts/Usings.cs"));
    }

    [Fact]
    public async Task ReportsFilesItCannotUse()
    {
        await _fixture.LoadAsync();

        Assert.Equal("Assets/Missing.cs: not a C# file of the loaded projects.", await OrganizeAsync(["Assets/Missing.cs"]));
        Assert.StartsWith("No project named 'Nope'. Source projects: Assembly-CSharp", await OrganizeAsync([], project: "Nope"), StringComparison.Ordinal);
    }

    private async Task<string> OrganizeAsync(string[] files, string? project = null, bool sort = true, bool preview = false) =>
        await _fixture.OrganizeUsings.OrganizeAsync(
            await _fixture.SolutionAsync(), files, project, new OrganizeUsingsOptions(Sort: sort, Preview: preview), RefactoringFixture.Token);
}
