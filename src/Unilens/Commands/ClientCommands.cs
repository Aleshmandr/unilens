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
        string? claudeProjectDir = Environment.GetEnvironmentVariable(ClaudeProjectDirVariable);
        string currentDirectory = Environment.CurrentDirectory;
        ProjectDiscovery discovery = DiscoverProject(claudeProjectDir, currentDirectory);

        // Outside a Unity project the fallback has no instructions, so a user-level install costs a session in another
        // repository almost nothing. The proxy serves it, so that it can move to the project of a folder the session moves to.
        ProxyTarget start = discovery.Root is { } root
            ? ProxyTarget.ForDaemon(new DaemonClient(DaemonIdentity.Create(root), InstancePaths.Default))
            : ProxyTarget.ForFallback(FallbackServer.DescribeMissingProject(discovery), instructions: null);
        // The folder the project was found from: the current folder when it lies in a worktree the session works in.
        StdioProxy proxy = new(start, discovery.StartFolder, identity => new DaemonClient(identity, InstancePaths.Default), stdout);
        return await proxy.RunAsync(stdin, cancellationToken).ConfigureAwait(false);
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
        string? sessionFolder = SessionFolder(claudeProjectDir);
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

    /// <summary>The folder in <c>CLAUDE_PROJECT_DIR</c> when it is a full path to an existing folder, else <c>null</c>.</summary>
    private static string? SessionFolder(string? claudeProjectDir)
    {
        claudeProjectDir = claudeProjectDir is null ? null : PathUtilities.FromPosixDrivePath(claudeProjectDir);
        return claudeProjectDir is { Length: > 0 } && Path.IsPathFullyQualified(claudeProjectDir) && Directory.Exists(claudeProjectDir)
            ? claudeProjectDir
            : null;
    }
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
/// Reports edited C# files' diagnostics and dependent errors as PostToolUse context for Claude Code or Codex. Never
/// starts a daemon, never fails the tool call, and prints nothing when there is nothing to say.
/// </summary>
internal static class HookCommand
{
    /// <summary>The whole hook must finish within this time.</summary>
    public static readonly TimeSpan Budget = TimeSpan.FromSeconds(8);

    /// <summary>Claude Code truncates longer context; stay well under its 10,000 characters.</summary>
    private const int MaxContextLength = 8000;

    public static async Task<int> RunAsync(bool codex, CancellationToken cancellationToken)
    {
        try
        {
            using CancellationTokenSource budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            budget.CancelAfter(Budget);
            string? context = await GetContextAsync(codex, budget.Token).ConfigureAwait(false);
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

    private static async Task<string?> GetContextAsync(bool codex, CancellationToken cancellationToken)
    {
        string input = await ReadInputAsync(Console.OpenStandardInput(), cancellationToken).ConfigureAwait(false);
        using JsonDocument document = JsonDocument.Parse(input);
        JsonElement message = document.RootElement;
        string? cwd = message.TryGetProperty("cwd", out JsonElement directory) && directory.ValueKind == JsonValueKind.String
            ? directory.GetString()
            : null;
        IReadOnlyCollection<string> files;
        if (codex)
        {
            files = CodexPatch.EditedFiles(message);
        }
        else if (message.TryGetProperty("tool_input", out JsonElement toolInput)
            && toolInput.TryGetProperty("file_path", out JsonElement path)
            && path.GetString() is { } file && file.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
        {
            files = [file];
        }
        else
        {
            return null;
        }

        // A patch may span multiple Unity projects. Share one diagnostics call and one dependent check per project.
        StringComparer comparer = StringComparer.FromComparison(PathUtilities.Comparison);
        IEnumerable<string> paths = files.Select(file => ResolveEditedFile(file, cwd)).Distinct(comparer);
        List<string> reports = [];
        foreach (IGrouping<string?, string> group in paths.GroupBy(ProjectRootLocator.Find, comparer))
        {
            if (group.Key is { } root
                && await DiagnosticsAsync(root, group, cancellationToken).ConfigureAwait(false) is { } text)
            {
                reports.Add(text);
            }
        }

        if (reports.Count == 0)
        {
            return null;
        }

        string context = "Unilens diagnostics after this edit:\n" + string.Join('\n', reports);
        const string suffix = "\n… (cut; call get_diagnostics for the rest)";
        return context.Length <= MaxContextLength ? context : context[..(MaxContextLength - suffix.Length)] + suffix;
    }

    private static async Task<string?> DiagnosticsAsync(string root, IEnumerable<string> files, CancellationToken cancellationToken)
    {
        // The daemon knows the project under its real path (links resolved); links inside the project stay as they are.
        DaemonClient client = new(DaemonIdentity.Create(root), InstancePaths.Default);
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
        string[] paths = [.. files.Select(file => Path.Combine(client.Identity.ProjectRoot, Path.GetRelativePath(root, file)))];
        CallToolResult result = await mcp.CallToolAsync(
            "get_diagnostics",
            new Dictionary<string, object?>
            {
                [paths.Length == 1 ? "file" : "files"] = paths.Length == 1 ? paths[0] : paths,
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

        return text;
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
