using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Unilens.Projects;

namespace Unilens.Proxy;

/// <summary>
/// The MCP server <c>unilens mcp</c> runs in process when it serves no project: outside a Unity project, or when the
/// project's daemon cannot be started. It has only <c>workspace_status</c>, which says why. It still answers the client
/// like any server: Claude Code skips a plugin's stdio server in every project for 15 minutes after the server once
/// closed before answering <c>initialize</c>.
/// </summary>
internal static class FallbackServer
{
    /// <summary>Serves until the client closes standard input.</summary>
    /// <param name="status">What <c>workspace_status</c> answers.</param>
    /// <param name="instructions">Server instructions, or <c>null</c> for none.</param>
    /// <param name="stdin">The client's messages.</param>
    /// <param name="stdout">The answers.</param>
    /// <param name="cancellationToken">Stops the server.</param>
    public static Task<int> RunAsync(string status, string? instructions, Stream stdin, Stream stdout, CancellationToken cancellationToken) =>
        RunAsync(() => status, instructions, stdin, stdout, cancellationToken);

    /// <summary>Serves until the client closes standard input; <paramref name="status"/> is read at every call.</summary>
    public static async Task<int> RunAsync(Func<string> status, string? instructions, Stream stdin, Stream stdout, CancellationToken cancellationToken)
    {
        McpServerTool statusTool = McpServerTool.Create(
            () => status(),
            new McpServerToolCreateOptions
            {
                Name = "workspace_status",
                Description = "Reports why Unilens serves no Unity project in this session: none was found (it lists the projects " +
                    "below the session's folder), or its daemon could not be started. In Claude Code 2.1.292 or later, call it after " +
                    "the session moves into a Unity project (/cd, a git worktree): Unilens then serves that project, and its other " +
                    "tools appear.",
                ReadOnly = true,
            });
        McpServerOptions options = new()
        {
            ServerInfo = new Implementation { Name = "unilens", Version = BuildInfo.Version },
            ServerInstructions = instructions,
            ToolCollection = [statusTool],
        };
        StreamServerTransport transport = new(stdin, stdout, "unilens", NullLoggerFactory.Instance);
        await using McpServer server = McpServer.Create(transport, options, NullLoggerFactory.Instance, serviceProvider: null);
        try
        {
            await server.RunAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // The client closed the server.
        }

        return 0;
    }

    /// <summary>What <c>workspace_status</c> says when <paramref name="discovery"/> found no single project.</summary>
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

            text.Append("Move the session into one of these folders (/cd in Claude Code 2.1.292 or later, then call workspace_status again; ");
            text.Append("with older versions and other clients, start a session there), or call a tool for one of them from the shell: ");
            text.Append("unilens call <tool> '<json arguments>' --project <path>");
            return text.ToString();
        }

        string searched = !discovery.SearchedBelow
            ? $"{folder} or its parent folders"
            : discovery.SearchCut
                ? $"{folder}, its parent folders or the subfolders searched before the search stopped at its limit"
                : $"{folder}, its parent folders or its subfolders {ProjectSearchLimits.Default.MaxDepth} levels down";
        return $"No Unity project found in {searched}: no folder with Assets/ and ProjectSettings/ProjectVersion.txt. " +
            "Move the session into a Unity project, or into a folder with one Unity project below it, to use Unilens (/cd in " +
            "Claude Code 2.1.292 or later, then call workspace_status again; with older versions and other clients, start a " +
            "session there).";
    }
}
