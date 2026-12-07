using System.IO.Pipes;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Unilens.Proxy;
using Unilens.Tests.Infrastructure;

namespace Unilens.Tests.Proxy;

/// <summary>
/// The server <c>unilens mcp</c> runs when it serves no project answers the client like any server: a server that closes
/// before answering <c>initialize</c> is skipped by Claude Code in every project for 15 minutes.
/// </summary>
public sealed class FallbackServerTests
{
    [Fact(Timeout = TestTimeouts.Connection)]
    public async Task AnswersTheClientWithItsInstructionsAndTheReasonItServesNothing()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        AnonymousPipeServerStream toServer = new(PipeDirection.Out);
        using AnonymousPipeClientStream serverInput = new(PipeDirection.In, toServer.ClientSafePipeHandle);
        using AnonymousPipeServerStream fromServer = new(PipeDirection.Out);
        using AnonymousPipeClientStream clientInput = new(PipeDirection.In, fromServer.ClientSafePipeHandle);
        Task<int> serving = FallbackServer.RunAsync("The daemon could not start.", "Use grep and Read.", serverInput, fromServer, cancellationToken);

        await using (McpClient client = await McpClient.CreateAsync(
            new StreamClientTransport(toServer, clientInput, NullLoggerFactory.Instance),
            loggerFactory: NullLoggerFactory.Instance,
            cancellationToken: cancellationToken))
        {
            Assert.Equal("Use grep and Read.", client.ServerInstructions);
            McpClientTool tool = Assert.Single(await client.ListToolsAsync(cancellationToken: cancellationToken));
            Assert.Equal("workspace_status", tool.Name);
            CallToolResult status = await client.CallToolAsync("workspace_status", cancellationToken: cancellationToken);
            Assert.Equal("The daemon could not start.", ((TextContentBlock)status.Content[0]).Text);
        }

        // The client closes standard input at the end of the session; the server then exits.
        await toServer.DisposeAsync();
        Assert.Equal(0, await serving.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken));
    }
}
