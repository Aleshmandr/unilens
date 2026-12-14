using System.Text;
using System.Text.Json;
using Unilens.Commands;
using Unilens.Tests.Infrastructure;

namespace Unilens.Tests.Commands;

public sealed class CodexPatchTests
{
    [Theory]
    [InlineData("\n")]
    [InlineData("\r\n")]
    public void ChecksEachSurvivingFileOnceIncludingMoveDestinations(string newline)
    {
        string patch = string.Join(newline,
            "*** Begin Patch",
            "*** Add File: Assets/A.cs",
            "+*** Update File: fake.cs",
            "*** Update File: Assets/A.cs",
            "*** Update File: B.cs",
            "*** Move to: B.txt",
            "*** Update File: old.txt",
            "*** Move to: Assets/Новая папка/B.CS",
            "*** Update File: C.cs",
            "*** Delete File: C.cs",
            "*** Delete File: D.cs",
            "*** Add File: E.cs.meta",
            "*** End Patch", "");
        Assert.Equal(["Assets/A.cs", "Assets/Новая папка/B.CS"], CodexPatch.EditedFiles(Event(patch)).Order());
    }

    [Fact]
    public void IgnoresFailedUnrelatedAndIncompleteEvents()
    {
        const string patch = "*** Begin Patch\n*** Update File: A.cs\n*** End Patch";
        Assert.Empty(CodexPatch.EditedFiles(Event(patch, response: "Exit code: 1\n")));
        Assert.Empty(CodexPatch.EditedFiles(Event(patch, tool: "Bash")));
        Assert.Empty(CodexPatch.EditedFiles(Event(patch, name: "PreToolUse")));
        Assert.Empty(CodexPatch.EditedFiles(Event(patch, cwd: "")));
        Assert.Empty(CodexPatch.EditedFiles(Event("*** Begin Patch\n*** Add File: A.cs")));
        Assert.Empty(CodexPatch.EditedFiles(Event("*** Update File: A.cs\n*** End Patch")));
        Assert.Empty(CodexPatch.EditedFiles(JsonSerializer.SerializeToElement(new { tool_input = 42 })));
    }

    [Theory]
    [InlineData("{broken")]
    [InlineData("{\"tool_input\":{\"file_path\":\"A.cs\"}}")]
    public async Task MalformedAndClaudeInputsNeverFailTheEdit(string input)
    {
        using TempFolder temp = TempFolder.Create();
        UnilensRun result = await UnilensExecutable.RunAsync(
            ["hook", "codex-post-tool-use"], temp.Folder("state"), Encoding.UTF8.GetBytes(input));
        Assert.Equal(0, result.ExitCode);
        Assert.Empty(result.Output);
        Assert.Empty(result.Error);
    }

    private static JsonElement Event(string patch, string cwd = "/project", string tool = "apply_patch",
        string name = "PostToolUse", string response = "Exit code: 0\n") =>
        JsonSerializer.SerializeToElement(new
        {
            hook_event_name = name,
            tool_name = tool,
            cwd,
            tool_input = new { command = patch },
            tool_response = response,
        });
}
