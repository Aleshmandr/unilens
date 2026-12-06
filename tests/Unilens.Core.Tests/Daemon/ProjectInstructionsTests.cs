using System.Text.Json;
using System.Text.RegularExpressions;
using ModelContextProtocol.Server;
using Unilens.Daemon;
using Unilens.Tests.Infrastructure;

namespace Unilens.Tests.Daemon;

/// <summary>The server instructions reach the model whole and name only tools and arguments that exist.</summary>
public sealed partial class ProjectInstructionsTests
{
    private static readonly IReadOnlyList<McpServerTool> Tools = ToolCatalog.Create(typeof(DaemonServer).Assembly);

    /// <summary>Snake-case words the instructions name that are not Unilens tools: arguments of the client's own tools.</summary>
    private static readonly HashSet<string> ClientWords = ["max_results"];

    [Fact]
    public void StayUnderTheLimitOfClaudeCodeWithALongProjectPath()
    {
        string root = "/Users/someone/Documents/Work/Clients/" + new string('x', 150) + "/UnityProject";

        foreach (string text in new[] { ProjectInstructions.Build(root), ProjectInstructions.BuildWithoutProjectFiles(root), ProjectInstructions.BuildWithoutProjectFiles(root, inWorktreeWithOthers: true) })
        {
            Assert.True(text.Length <= ProjectInstructions.MaxLength, $"{text.Length} characters");
            Assert.StartsWith($"Unity project at {root}", text, StringComparison.Ordinal);
        }

        Assert.InRange(ProjectInstructions.Build(string.Empty).Length, 1200, 1800);
    }

    [Fact]
    public void NameEveryToolAnAgentNeedsAndOnlyToolsThatExist()
    {
        HashSet<string> tools = [.. Tools.Select(tool => tool.ProtocolTool.Name)];
        string text = ProjectInstructions.Build("/project");
        HashSet<string> named = [.. ToolName().Matches(text).Select(match => match.Value).Where(word => !ClientWords.Contains(word))];

        Assert.All(named, name => Assert.Contains(name, tools));
        Assert.All(ToolName().Matches(ProjectInstructions.BuildWithoutProjectFiles("/project")), match => Assert.Contains(match.Value, tools));
        Assert.All(ToolName().Matches(ProjectInstructions.BuildWithoutProjectFiles("/project", inWorktreeWithOthers: true)), match => Assert.Contains(match.Value, tools));
        Assert.Superset(named, new HashSet<string>
        {
            "find_symbol", "go_to_definition", "find_references", "find_implementations", "call_hierarchy", "symbol_info",
            "file_outline", "rename_symbol", "safe_delete", "get_diagnostics", "find_serialized_field_usages",
            "find_asset_references", "workspace_status",
        });
    }

    [Theory]
    [InlineData("get_diagnostics", "includeDependents")]
    [InlineData("rename_symbol", "preview")]
    public void NameArgumentsTheToolsTake(string tool, string argument)
    {
        JsonElement schema = Tools.Single(candidate => candidate.ProtocolTool.Name == tool).ProtocolTool.InputSchema;

        Assert.True(schema.GetProperty("properties").TryGetProperty(argument, out _));
        Assert.Contains($"{argument}: true", ProjectInstructions.Build("/project"), StringComparison.Ordinal);
    }

    [Fact]
    public void SayThatNoCodeIsLoadedWhileUnityHasWrittenNoProjectFiles()
    {
        using TempFolder temp = TempFolder.Create();
        string root = temp.UnityProject("Worktree");

        Assert.Equal(ProjectInstructions.BuildWithoutProjectFiles(root), ProjectInstructions.For(root));
        Assert.Contains("no C# loaded", ProjectInstructions.For(root), StringComparison.Ordinal);

        File.WriteAllText(Path.Combine(root, "Assembly-CSharp.csproj"), "<Project />");
        Assert.Equal(ProjectInstructions.Build(root), ProjectInstructions.For(root));
    }

    [GeneratedRegex(@"\b[a-z]+(?:_[a-z]+)+\b")]
    private static partial Regex ToolName();
}
