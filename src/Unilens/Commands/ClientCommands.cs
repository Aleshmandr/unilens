using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Unilens.Daemon;
using Unilens.Instances;
using Unilens.Projects;
using Unilens.Proxy;
using Unilens.Workspace;

namespace Unilens.Commands;

/// <summary><c>unilens mcp</c>: the stdio entry point MCP clients start.</summary>
internal static class McpCommand
{
    /// <summary>The session's folder, which Claude Code sets for the MCP servers it starts.</summary>
    private const string ClaudeProjectDirVariable = "CLAUDE_PROJECT_DIR";

    public static async Task<int> RunAsync(CancellationToken cancellationToken)
    {
        Stream stdin = Console.OpenStandardInput();
        Stream stdout = Console.OpenStandardOutput();
        ProjectDiscovery discovery = DiscoverProject(Environment.GetEnvironmentVariable(ClaudeProjectDirVariable), Environment.CurrentDirectory);
        if (discovery.Root is not { } root)
        {
            return await RunOutsideProjectAsync(discovery, stdin, stdout, cancellationToken).ConfigureAwait(false);
        }

        DaemonClient client = new(DaemonIdentity.Create(root), InstancePaths.Default);
        return await new StdioProxy(client, stdout).RunAsync(stdin, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// The project to serve. The session's folder that Claude Code names in <c>CLAUDE_PROJECT_DIR</c> comes first: it is
    /// where the agent works even when the server is started in another folder. The current folder is the fallback, and
    /// the only start for other clients. The current folder wins when it lies in a linked git worktree of the session
    /// folder's repository: Claude Code may keep <c>CLAUDE_PROJECT_DIR</c> at the main checkout for a session that works
    /// in a worktree, and serving the main checkout there would answer, and refactor, the wrong files.
    /// </summary>
    internal static ProjectDiscovery DiscoverProject(string? claudeProjectDir, string currentDirectory)
    {
        claudeProjectDir = claudeProjectDir is null ? null : PathUtilities.FromPosixDrivePath(claudeProjectDir);
        string? sessionFolder = claudeProjectDir is { Length: > 0 } && Path.IsPathFullyQualified(claudeProjectDir) && Directory.Exists(claudeProjectDir)
            ? claudeProjectDir
            : null;
        if (sessionFolder is not null && GitWorktrees.IsInOtherWorktreeOfSameRepository(currentDirectory, sessionFolder))
        {
            return ProjectRootLocator.Discover(currentDirectory);
        }

        ProjectDiscovery primary = ProjectRootLocator.Discover(sessionFolder ?? currentDirectory);
        if (primary.Root is null && sessionFolder is not null)
        {
            ProjectDiscovery fromCurrentFolder = ProjectRootLocator.Discover(currentDirectory);
            if (fromCurrentFolder.Root is not null)
            {
                return fromCurrentFolder;
            }
        }

        return primary;
    }

    /// <summary>What the <c>workspace_status</c> of the fallback server says when no single project was found.</summary>
    internal static string DescribeMissingProject(ProjectDiscovery discovery)
    {
        string folder = discovery.StartFolder;
        if (discovery.ProjectsBelow.Count > 1 || (discovery.ProjectsBelow.Count == 1 && discovery.SearchCut))
        {
            StringBuilder text = new();
            text.Append(folder).Append(" is not inside a Unity project, and Unilens serves one project per session. Unity projects below it");
            text.Append(discovery.SearchCut ? " (the search stopped at its limit; there may be more):" : ":").Append('\n');
            foreach (string project in discovery.ProjectsBelow)
            {
                text.Append("- ").Append(project).Append('\n');
            }

            text.Append("Start the session in one of these folders, or call a tool for one of them from the shell: ");
            text.Append("unilens call <tool> '<json arguments>' --project <path>");
            return text.ToString();
        }

        string searched = !discovery.SearchedBelow
            ? $"{folder} or its parent folders"
            : discovery.SearchCut
                ? $"{folder}, its parent folders or the subfolders searched before the search stopped at its limit"
                : $"{folder}, its parent folders or its subfolders {ProjectSearchLimits.Default.MaxDepth} levels down";
        return $"No Unity project found in {searched}: no folder with Assets/ and ProjectSettings/ProjectVersion.txt. " +
            "Start the session in a Unity project, or in a folder with one Unity project below it, to use Unilens.";
    }

    /// <summary>
    /// The fallback server with only <c>workspace_status</c> and no instructions, so a user-level install costs a session
    /// outside Unity projects almost nothing.
    /// </summary>
    private static Task<int> RunOutsideProjectAsync(ProjectDiscovery discovery, Stream stdin, Stream stdout, CancellationToken cancellationToken) =>
        FallbackServer.RunAsync(DescribeMissingProject(discovery), instructions: null, stdin, stdout, cancellationToken);
}

/// <summary>The project of <c>call</c> and <c>stop</c>: from <c>--project</c>, or else from the current folder.</summary>
internal static class CommandProject
{
    /// <summary>
    /// The project root, or <c>null</c> after printing why there is none. A relative <paramref name="project"/> is taken
    /// from the current folder; on Windows it may be spelled as Git Bash or WSL do (<see cref="PathUtilities.ToFullPath"/>).
    /// </summary>
    public static string? Resolve(string? project, string hint)
    {
        // An empty --project is most likely an unset variable in a script; the current folder's project could be the
        // wrong one, so it stays an error, as it was when Path.GetFullPath rejected it.
        if (project is { Length: 0 })
        {
            Console.Error.WriteLine("unilens: --project is empty; give the Unity project's folder, or leave --project out to use the current folder");
            return null;
        }

        string start = project is null ? Environment.CurrentDirectory : PathUtilities.ToFullPath(project, Environment.CurrentDirectory);
        ProjectDiscovery discovery = ProjectRootLocator.Discover(start);
        if (discovery.Root is { } root)
        {
            return root;
        }

        Console.Error.WriteLine(discovery.ProjectsBelow.Count > 0
            ? $"unilens: {discovery.StartFolder} is not inside a Unity project; Unity projects below it: {string.Join(", ", discovery.ProjectsBelow)}; use --project"
            : $"unilens: not inside a Unity project; {hint}");
        return null;
    }
}

/// <summary><c>unilens call &lt;tool&gt; [json]</c>: a debugging aid that calls one tool and prints its text.</summary>
internal static class CallCommand
{
    public static async Task<int> RunAsync(string tool, string? argumentsJson, string? project, TimeSpan timeout, CancellationToken cancellationToken)
    {
        Dictionary<string, object?> arguments = [];
        if (!string.IsNullOrWhiteSpace(argumentsJson))
        {
            try
            {
                using JsonDocument document = JsonDocument.Parse(argumentsJson);
                if (document.RootElement.ValueKind != JsonValueKind.Object)
                {
                    Console.Error.WriteLine("unilens: the arguments must be a JSON object");
                    return 2;
                }

                foreach (JsonProperty property in document.RootElement.EnumerateObject())
                {
                    arguments[property.Name] = property.Value.Clone();
                }
            }
            catch (JsonException exception)
            {
                Console.Error.WriteLine($"unilens: invalid JSON arguments: {exception.Message}");
                return 2;
            }
        }

        string? root = CommandProject.Resolve(project, "use --project");
        if (root is null)
        {
            return 2;
        }

        using CancellationTokenSource timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutSource.CancelAfter(timeout);
        DaemonClient client = new(DaemonIdentity.Create(root), InstancePaths.Default);
        try
        {
            NetworkStream? stream = await client.ConnectOrStartAsync(timeoutSource.Token).ConfigureAwait(false);
            if (stream is null)
            {
                string? problem = client.Paths.FindProblem();
                Console.Error.WriteLine($"unilens: cannot start or reach the daemon for {root} (log: {client.Paths.LogFile(client.Identity.Id)}){(problem is null ? null : ". " + problem)}");
                return 1;
            }

            await using McpClient mcp = await DaemonMcp.ConnectAsync(stream, timeoutSource.Token).ConfigureAwait(false);
            CallToolResult result = await mcp.CallToolAsync(tool, arguments, cancellationToken: timeoutSource.Token).ConfigureAwait(false);
            Console.WriteLine(DaemonMcp.GetText(result));
            return result.IsError == true ? 1 : 0;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            Console.Error.WriteLine($"unilens: no result within {timeout.TotalSeconds:0} s");
            return 1;
        }
        catch (McpException exception)
        {
            Console.Error.WriteLine($"unilens: {exception.Message}");
            return 1;
        }
    }
}

/// <summary>
/// <c>unilens hook claude-post-tool-use</c>: after Edit or Write of a <c>.cs</c> file in a Unity project with a running
/// daemon, reports the file's diagnostics (and those of its dependents) to Claude Code as additional context. Never
/// starts a daemon, never fails the tool call, and prints nothing when there is nothing to say.
/// </summary>
internal static class HookCommand
{
    /// <summary>The whole hook must finish within this time.</summary>
    public static readonly TimeSpan Budget = TimeSpan.FromSeconds(8);

    /// <summary>Claude Code truncates longer context; stay well under its 10,000 characters.</summary>
    private const int MaxContextLength = 8000;

    public static async Task<int> RunAsync(CancellationToken cancellationToken)
    {
        try
        {
            using CancellationTokenSource budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            budget.CancelAfter(Budget);
            string? context = await GetContextAsync(budget.Token).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(context))
            {
                string json = JsonSerializer.Serialize(new Dictionary<string, object>
                {
                    ["hookSpecificOutput"] = new Dictionary<string, string>
                    {
                        ["hookEventName"] = "PostToolUse",
                        ["additionalContext"] = context,
                    },
                });
                await using Stream stdout = Console.OpenStandardOutput();
                await stdout.WriteAsync(Encoding.UTF8.GetBytes(json + "\n"), CancellationToken.None).ConfigureAwait(false);
            }
        }
        catch (Exception)
        {
            // A hook must never break the agent's tool call; any failure means "nothing to report".
        }

        return 0;
    }

    /// <summary>
    /// Reads the hook input as UTF-8, which Claude Code sends. Not <see cref="Console.In"/>: on Windows it decodes with the
    /// console's code page (an OEM one such as 866 or 437), which garbles a path with non-ASCII letters.
    /// </summary>
    internal static async Task<string> ReadInputAsync(Stream stdin, CancellationToken cancellationToken)
    {
        using StreamReader reader = new(stdin, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        return await reader.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task<string?> GetContextAsync(CancellationToken cancellationToken)
    {
        string input = await ReadInputAsync(Console.OpenStandardInput(), cancellationToken).ConfigureAwait(false);
        using JsonDocument document = JsonDocument.Parse(input);
        if (!document.RootElement.TryGetProperty("tool_input", out JsonElement toolInput)
            || !toolInput.TryGetProperty("file_path", out JsonElement filePathElement)
            || filePathElement.GetString() is not { } filePath
            || !filePath.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        string? workingDirectory = document.RootElement.TryGetProperty("cwd", out JsonElement cwd) && cwd.ValueKind == JsonValueKind.String
            ? cwd.GetString()
            : null;
        filePath = ResolveEditedFile(filePath, workingDirectory);
        string? root = ProjectRootLocator.Find(filePath);
        if (root is null)
        {
            return null;
        }

        // The daemon knows the project under its real path (links resolved); links inside the project stay as they are.
        DaemonClient client = new(DaemonIdentity.Create(root), InstancePaths.Default);
        filePath = Path.Combine(client.Identity.ProjectRoot, Path.GetRelativePath(root, filePath));
        if (client.ReadInstance() is null)
        {
            return null;
        }

        NetworkStream? stream = await client.TryConnectAsync(cancellationToken).ConfigureAwait(false);
        if (stream is null)
        {
            return null;
        }

        await using McpClient mcp = await DaemonMcp.ConnectAsync(stream, cancellationToken).ConfigureAwait(false);
        CallToolResult result = await mcp.CallToolAsync(
            "get_diagnostics",
            new Dictionary<string, object?>
            {
                ["file"] = filePath,
                ["includeDependents"] = true,
                ["minSeverity"] = "warning",
                ["timeBudgetMs"] = 5000,
            },
            cancellationToken: cancellationToken).ConfigureAwait(false);
        if (result.IsError == true)
        {
            return null;
        }

        // Silent without C# loaded too (no project files yet): the server instructions and the tools say so once, not
        // after every edit.
        string text = DaemonMcp.GetText(result).Trim();
        if (text.Length == 0
            || text.StartsWith("No diagnostics", StringComparison.OrdinalIgnoreCase)
            || text.StartsWith(ProjectSession.NoCodeMessagePrefix, StringComparison.Ordinal))
        {
            return null;
        }

        string context = "Unilens diagnostics after this edit:\n" + text;
        return context.Length <= MaxContextLength ? context : context[..MaxContextLength] + "\n… (cut; call get_diagnostics for the rest)";
    }

    /// <summary>
    /// The full path of the file an edit names. A relative path is taken from the session's folder (the hook input's
    /// <c>cwd</c>), or else from the current folder; on Windows either may be spelled as Git Bash or WSL do
    /// (<see cref="PathUtilities.ToFullPath"/>).
    /// </summary>
    internal static string ResolveEditedFile(string filePath, string? workingDirectory)
    {
        string baseFolder = workingDirectory is { Length: > 0 }
            ? PathUtilities.ToFullPath(workingDirectory, Environment.CurrentDirectory)
            : Environment.CurrentDirectory;
        return PathUtilities.ToFullPath(filePath, baseFolder);
    }
}

/// <summary>An MCP client over a daemon socket, for <c>call</c> and the hook.</summary>
internal static class DaemonMcp
{
    public static async Task<McpClient> ConnectAsync(NetworkStream stream, CancellationToken cancellationToken)
    {
        StreamClientTransport transport = new(stream, stream, NullLoggerFactory.Instance);
        McpClientOptions options = new()
        {
            ClientInfo = new Implementation { Name = "unilens-cli", Version = BuildInfo.Version },
        };
        return await McpClient.CreateAsync(transport, options, NullLoggerFactory.Instance, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The text blocks of a tool result joined by newlines.</summary>
    public static string GetText(CallToolResult result) =>
        string.Join("\n", result.Content.OfType<TextContentBlock>().Select(block => block.Text));
}
