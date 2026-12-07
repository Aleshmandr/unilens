using System.IO.Pipes;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Unilens.Daemon;
using Unilens.Tests.Infrastructure;

namespace Unilens.Tests.Daemon;

/// <summary>A missing or mistyped argument gets an answer that names it instead of the SDK's generic error.</summary>
public sealed class ToolArgumentsTests
{
    private static readonly IReadOnlyList<McpServerTool> Tools = ToolCatalog.Create(typeof(DaemonServer).Assembly);

    [Fact]
    public void NamesAMissingArgumentAndTheParameters()
    {
        string? problem = Check("find_symbol", """{"name": "EntityHealth"}""");

        Assert.NotNull(problem);
        Assert.StartsWith("Invalid arguments for 'find_symbol': missing required argument 'query'.", problem, StringComparison.Ordinal);
        Assert.Contains("Unknown argument: 'name'.", problem, StringComparison.Ordinal);
        Assert.Contains("Parameters: query (string) required, kind (string)", problem, StringComparison.Ordinal);
    }

    [Fact]
    public void NamesAnArgumentOfTheWrongType()
    {
        Assert.Contains("argument 'ids' must be an array of strings", Check("get_diagnostics", """{"ids": "CS0103"}"""), StringComparison.Ordinal);
        Assert.Contains("argument 'limit' must be an integer", Check("find_symbol", """{"query": "Player", "limit": "many"}"""), StringComparison.Ordinal);
        Assert.Contains("missing required argument 'newName'", Check("rename_symbol", """{"symbol": "Player", "name": "Hero"}"""), StringComparison.Ordinal);
    }

    [Fact]
    public void AcceptsArgumentsThatFitTheSchema()
    {
        Assert.Null(Check("find_symbol", """{"query": "Player", "limit": 5, "kind": null}"""));
        Assert.Null(Check("find_symbol", """{"query": "Player", "limit": "5"}"""));
        Assert.Null(Check("get_diagnostics", """{"ids": ["CS0103"], "includeDependents": true}"""));
        // An unknown argument alone is ignored, as the SDK ignores it.
        Assert.Null(Check("find_symbol", """{"query": "Player", "extra": 1}"""));
    }

    [Fact(Timeout = TestTimeouts.Connection)]
    public async Task TheServerAnswersWithTheProblemBeforeBindingTheArguments()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        McpServerTool echo = McpServerTool.Create((string query, int limit = 1) => $"{query} {limit}", new McpServerToolCreateOptions { Name = "echo" });
        McpServerOptions options = new() { ToolCollection = [echo] };
        ToolArguments.Register(options);

        using AnonymousPipeServerStream toServer = new(PipeDirection.Out);
        using AnonymousPipeClientStream serverInput = new(PipeDirection.In, toServer.ClientSafePipeHandle);
        using AnonymousPipeServerStream fromServer = new(PipeDirection.Out);
        using AnonymousPipeClientStream clientInput = new(PipeDirection.In, fromServer.ClientSafePipeHandle);
        using CancellationTokenSource serverStopping = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        await using McpServer server = McpServer.Create(new StreamServerTransport(serverInput, fromServer), options, NullLoggerFactory.Instance);
        Task serving = server.RunAsync(serverStopping.Token);
        await using McpClient client = await McpClient.CreateAsync(
            new StreamClientTransport(toServer, clientInput, NullLoggerFactory.Instance),
            loggerFactory: NullLoggerFactory.Instance,
            cancellationToken: cancellationToken);

        CallToolResult wrong = await client.CallToolAsync("echo", new Dictionary<string, object?> { ["name"] = "x" }, cancellationToken: cancellationToken);
        CallToolResult numericString = await client.CallToolAsync("echo", new Dictionary<string, object?> { ["query"] = "x", ["limit"] = "7" }, cancellationToken: cancellationToken);

        Assert.True(wrong.IsError);
        Assert.StartsWith("Invalid arguments for 'echo': missing required argument 'query'.", ((TextContentBlock)wrong.Content[0]).Text, StringComparison.Ordinal);
        Assert.NotEqual(true, numericString.IsError);
        Assert.Equal("x 7", ((TextContentBlock)numericString.Content[0]).Text);
        await serverStopping.CancelAsync();
        await Task.WhenAny(serving, Task.Delay(TimeSpan.FromSeconds(5), CancellationToken.None));
    }

    private static string? Check(string toolName, string json)
    {
        Tool tool = Tools.Single(t => t.ProtocolTool.Name == toolName).ProtocolTool;
        Dictionary<string, JsonElement> arguments = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json)!;
        return ToolArguments.Check(tool, arguments);
    }
}
