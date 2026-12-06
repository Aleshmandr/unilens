using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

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
    public static async Task<int> RunAsync(string status, string? instructions, Stream stdin, Stream stdout, CancellationToken cancellationToken)
    {
        McpServerTool statusTool = McpServerTool.Create(
            () => status,
            new McpServerToolCreateOptions
            {
                Name = "workspace_status",
                Description = "Reports why Unilens serves no Unity project in this session: none was found (it lists the projects " +
                    "below the session's folder), or its daemon could not be started.",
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
}
