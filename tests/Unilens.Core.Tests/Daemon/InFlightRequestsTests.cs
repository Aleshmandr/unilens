using System.IO.Pipes;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Unilens.Daemon;
using Unilens.Tests.Infrastructure;

namespace Unilens.Tests.Daemon;

/// <summary>How a stopping daemon lets the requests in flight finish before it closes their connections.</summary>
public sealed class InFlightRequestsTests
{
    [Fact(Timeout = TestTimeouts.Connection)]
    public async Task DrainWaitsForTheAnswersInFlightAndTakesNoNewRequests()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        TaskCompletionSource started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int laterCalls = 0;
        McpServerTool slow = McpServerTool.Create(
            async () =>
            {
                started.SetResult();
                await release.Task.ConfigureAwait(false);
                return "written";
            },
            new McpServerToolCreateOptions { Name = "slow" });
        McpServerTool later = McpServerTool.Create(
            () =>
            {
                Interlocked.Increment(ref laterCalls);
                return "later";
            },
            new McpServerToolCreateOptions { Name = "later" });
        McpServerOptions options = new() { ToolCollection = [slow, later] };
        InFlightRequests requests = new();
        requests.Track(options);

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

        Task<CallToolResult> slowCall = client.CallToolAsync("slow", cancellationToken: cancellationToken).AsTask();
        // Not until requests.IsEmpty turns false: the initialize request stays tracked for a moment after its answer has
        // reached the client, and a drain begun then would turn the slow call away.
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);

        Task<bool> drain = requests.DrainAsync(TimeSpan.FromSeconds(10));
        Task<CallToolResult> laterCall = client.CallToolAsync("later", cancellationToken: cancellationToken).AsTask();
        await Task.Delay(200, cancellationToken);
        Assert.False(drain.IsCompleted);

        release.SetResult();

        Assert.True(await drain.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken));
        // A request that came during the drain was not run, so the client may safely send it again.
        Assert.Equal(0, laterCalls);
        Assert.False(laterCall.IsCompleted);
        // The answer was sent before the drain ended, so closing the connection now loses nothing.
        await serverStopping.CancelAsync();
        CallToolResult result = await slowCall.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
        Assert.Equal("written", ((TextContentBlock)result.Content[0]).Text);
        await Task.WhenAny(serving, Task.Delay(TimeSpan.FromSeconds(5), CancellationToken.None));
    }

    [Fact(Timeout = TestTimeouts.Connection)]
    public async Task DrainDoesNotWaitForAnOpenSubscriptionsListen()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        McpServerTool tool = McpServerTool.Create(() => "done", new McpServerToolCreateOptions { Name = "tool" });
        McpServerOptions options = new() { ToolCollection = [tool] };
        InFlightRequests requests = new();
        requests.Track(options);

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
        TaskCompletionSource acknowledged = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await using IAsyncDisposable handler = client.RegisterNotificationHandler(
            NotificationMethods.SubscriptionsAcknowledgedNotification,
            (_, _) =>
            {
                acknowledged.TrySetResult();
                return ValueTask.CompletedTask;
            });

        // Claude Code opens one as soon as it has connected, and keeps it open for the whole session.
        using CancellationTokenSource listening = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        SubscriptionsListenRequestParams listenParams = new() { Notifications = new() { ToolsListChanged = true } };
        Task<JsonRpcResponse> listen = client.SendRequestAsync(
            new JsonRpcRequest
            {
                Method = RequestMethods.SubscriptionsListen,
                Params = JsonSerializer.SerializeToNode(listenParams, McpJsonUtilities.DefaultOptions),
            },
            listening.Token);
        await acknowledged.Task.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);

        Assert.True(await requests.DrainAsync(TimeSpan.FromSeconds(10)).WaitAsync(TimeSpan.FromSeconds(2), cancellationToken));
        Assert.False(listen.IsCompleted);

        await listening.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => listen);
        await serverStopping.CancelAsync();
        await Task.WhenAny(serving, Task.Delay(TimeSpan.FromSeconds(5), CancellationToken.None));
    }
}
