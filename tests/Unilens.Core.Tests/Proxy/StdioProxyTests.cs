using System.IO.Pipes;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Unilens.Daemon;
using Unilens.Instances;
using Unilens.Proxy;

namespace Unilens.Tests.Proxy;

/// <summary>The stdio proxy against a fake daemon that drops its connection, as a daemon that stops does.</summary>
public sealed class StdioProxyTests
{
    private const string Initialize = """{"jsonrpc":"2.0","id":0,"method":"initialize","params":{}}""";
    private const string Initialized = """{"jsonrpc":"2.0","method":"notifications/initialized"}""";

    [Fact]
    public async Task FailsTheRequestsOfALostDaemonOnceAndWarnsWhenAChangeMayHaveBeenWritten()
    {
        await using ProxyHarness harness = await ProxyHarness.StartAsync();
        FakeConnection first = await harness.InitializeAsync();

        await harness.SendAsync(Call(1, "rename_symbol", """{"symbol":"A","newName":"B"}"""));
        await harness.SendAsync(Call(2, "find_symbol", """{"query":"A"}"""));
        await harness.SendAsync(Call(3, "rename_symbol", """{"symbol":"A","newName":"B","preview":true}"""));
        for (int index = 0; index < 3; index++)
        {
            await first.ReadLineAsync();
        }

        first.Dispose();

        Dictionary<string, string> errors = [];
        for (int index = 0; index < 3; index++)
        {
            using JsonDocument response = JsonDocument.Parse(await harness.ReadLineAsync());
            errors.Add(response.RootElement.GetProperty("id").GetRawText(), response.RootElement.GetProperty("error").GetProperty("message").GetString()!);
        }

        Assert.Contains("may already have been written", errors["1"], StringComparison.Ordinal);
        Assert.Contains("send it again", errors["2"], StringComparison.Ordinal);
        Assert.Contains("send it again", errors["3"], StringComparison.Ordinal);

        // The new daemon gets the remembered initialize; the client already has its answer, so the replayed one is dropped.
        FakeConnection second = await harness.NextConnectionAsync();
        Assert.Equal(Initialize, await second.ReadLineAsync());
        Assert.Equal(Initialized, await second.ReadLineAsync());
        await second.WriteLineAsync("""{"jsonrpc":"2.0","id":0,"result":{}}""");
        await harness.SendAsync(Call(4, "find_symbol", """{"query":"A"}"""));
        Assert.Contains("\"method\":\"tools/call\"", await second.ReadLineAsync(), StringComparison.Ordinal);
        await second.WriteLineAsync("""{"jsonrpc":"2.0","id":4,"result":{"content":[]}}""");
        Assert.Equal("""{"jsonrpc":"2.0","id":4,"result":{"content":[]}}""", await harness.ReadLineAsync());
    }

    [Fact]
    public async Task ForwardsTheReplayedInitializeAnswerWhenTheLostDaemonNeverAnswered()
    {
        await using ProxyHarness harness = await ProxyHarness.StartAsync();
        FakeConnection first = await harness.NextConnectionAsync();
        await harness.SendAsync(Initialize);
        Assert.Equal(Initialize, await first.ReadLineAsync());
        first.Dispose();

        FakeConnection second = await harness.NextConnectionAsync();
        Assert.Equal(Initialize, await second.ReadLineAsync());
        await second.WriteLineAsync("""{"jsonrpc":"2.0","id":0,"result":{"serverInfo":{"name":"unilens"}}}""");

        Assert.Equal("""{"jsonrpc":"2.0","id":0,"result":{"serverInfo":{"name":"unilens"}}}""", await harness.ReadLineAsync());
        await harness.SendAsync(Call(1, "find_symbol", """{"query":"A"}"""));
        await second.ReadLineAsync();
        await second.WriteLineAsync("""{"jsonrpc":"2.0","id":1,"result":{}}""");
        Assert.Equal("""{"jsonrpc":"2.0","id":1,"result":{}}""", await harness.ReadLineAsync());
    }

    [Fact]
    public async Task AnswersEveryRequestSentWhileReconnectingExactlyOnce()
    {
        await using ProxyHarness harness = await ProxyHarness.StartAsync();
        FakeConnection first = await harness.InitializeAsync();
        Task answering = harness.AnswerEveryCallOnLaterConnectionsAsync();

        // The daemon goes away while the client keeps sending: some requests reach it, some are written as it closes.
        const int Count = 300;
        int answeredByFirst = 0;
        Task firstDaemon = Task.Run(async () =>
        {
            while (await first.TryReadLineAsync() is { } line && ++answeredByFirst < 40)
            {
                await first.WriteLineAsync($$$"""{"jsonrpc":"2.0","id":{{{StdioProxy.Inspect(line).Id}}},"result":{}}""");
            }

            first.Dispose();
        }, TestContext.Current.CancellationToken);
        for (int id = 1; id <= Count; id++)
        {
            await harness.SendAsync(Call(id, "find_symbol", """{"query":"A"}"""));
        }

        await firstDaemon;
        Dictionary<string, int> answers = [];
        while (answers.Count < Count)
        {
            using JsonDocument response = JsonDocument.Parse(await harness.ReadLineAsync());
            string id = response.RootElement.GetProperty("id").GetRawText();
            answers[id] = answers.GetValueOrDefault(id) + 1;
        }

        // A second answer to any of them would arrive right after the first.
        await Task.Delay(300, TestContext.Current.CancellationToken);
        Assert.False(harness.HasPendingOutput, "a request was answered twice");
        Assert.All(answers.Values, count => Assert.Equal(1, count));
        Assert.False(answering.IsFaulted);
    }

    private static string Call(int id, string tool, string arguments) =>
        $$$"""{"jsonrpc":"2.0","id":{{{id}}},"method":"tools/call","params":{"name":"{{{tool}}}","arguments":{{{arguments}}}}}""";

    private sealed class ProxyHarness : IAsyncDisposable
    {
        private readonly string _folder;
        private readonly Socket _listener;
        private readonly Channel<FakeConnection> _connections = Channel.CreateUnbounded<FakeConnection>();
        private readonly AnonymousPipeServerStream _stdin = new(PipeDirection.Out);
        private readonly AnonymousPipeClientStream _proxyStdin;
        private readonly AnonymousPipeServerStream _proxyStdout = new(PipeDirection.Out);
        private readonly AnonymousPipeClientStream _stdout;
        private readonly StreamReader _stdoutReader;
        private readonly CancellationTokenSource _stopping = new();
        private Task<string?>? _pendingRead;
        private Task? _acceptLoop;
        private Task<int>? _proxy;

        private ProxyHarness(string folder)
        {
            _folder = folder;
            _listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            _proxyStdin = new AnonymousPipeClientStream(PipeDirection.In, _stdin.ClientSafePipeHandle);
            _stdout = new AnonymousPipeClientStream(PipeDirection.In, _proxyStdout.ClientSafePipeHandle);
            _stdoutReader = new StreamReader(_stdout, new UTF8Encoding(false));
        }

        public bool HasPendingOutput
        {
            get
            {
                _pendingRead ??= _stdoutReader.ReadLineAsync();
                return _pendingRead.IsCompleted;
            }
        }

        public static async Task<ProxyHarness> StartAsync()
        {
            // Short: macOS limits socket paths to 104 bytes.
            ProxyHarness harness = new(Directory.CreateTempSubdirectory("ulp-").FullName);
            await harness.StartCoreAsync();
            return harness;
        }

        public async Task<FakeConnection> InitializeAsync()
        {
            FakeConnection connection = await NextConnectionAsync();
            await SendAsync(Initialize);
            Assert.Equal(Initialize, await connection.ReadLineAsync());
            await connection.WriteLineAsync("""{"jsonrpc":"2.0","id":0,"result":{}}""");
            Assert.Equal("""{"jsonrpc":"2.0","id":0,"result":{}}""", await ReadLineAsync());
            await SendAsync(Initialized);
            Assert.Equal(Initialized, await connection.ReadLineAsync());
            return connection;
        }

        public async Task<FakeConnection> NextConnectionAsync()
        {
            using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(10));
            return await _connections.Reader.ReadAsync(timeout.Token);
        }

        /// <summary>Plays the daemons after the first: answers initialize and every tool call.</summary>
        public async Task AnswerEveryCallOnLaterConnectionsAsync()
        {
            await foreach (FakeConnection connection in _connections.Reader.ReadAllAsync(_stopping.Token))
            {
                _ = Task.Run(async () =>
                {
                    while (await connection.TryReadLineAsync() is { } line)
                    {
                        (string? method, string? id, _) = StdioProxy.Inspect(line);
                        if (method is "initialize" or "tools/call" && id is not null)
                        {
                            await connection.WriteLineAsync($$$"""{"jsonrpc":"2.0","id":{{{id}}},"result":{}}""");
                        }
                    }
                });
            }
        }

        public async Task SendAsync(string line)
        {
            await _stdin.WriteAsync(Encoding.UTF8.GetBytes(line + "\n"));
            await _stdin.FlushAsync();
        }

        public async Task<string> ReadLineAsync()
        {
            Task<string?> read = _pendingRead ?? _stdoutReader.ReadLineAsync();
            _pendingRead = null;
            string? line = await read.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.NotNull(line);
            return line;
        }

        public async ValueTask DisposeAsync()
        {
            _stdin.Dispose();
            if (_proxy is not null)
            {
                await _proxy.WaitAsync(TimeSpan.FromSeconds(10));
            }

            await _stopping.CancelAsync();
            _listener.Dispose();
            if (_acceptLoop is not null)
            {
                await _acceptLoop;
            }

            _proxyStdout.Dispose();
            _stdoutReader.Dispose();
            _proxyStdin.Dispose();
            _stopping.Dispose();
            Directory.Delete(_folder, recursive: true);
        }

        private async Task StartCoreAsync()
        {
            InstancePaths paths = new(Path.Combine(_folder, "state"), Path.Combine(_folder, "sockets"));
            Assert.True(paths.TryCreateSocketDirectory(out string? problem), problem);
            DaemonIdentity identity = new(Path.Combine(_folder, "project"), "0123456789abcdef");
            string socketPath = paths.SocketPath(identity.Id);
            _listener.Bind(new UnixDomainSocketEndPoint(socketPath));
            _listener.Listen(8);
            new InstanceInfo(Environment.ProcessId, identity.ProjectRoot, BuildInfo.Version, socketPath, DateTimeOffset.UtcNow).Write(paths.InstanceFile(identity.Id));
            _acceptLoop = AcceptAsync();
            _proxy = Task.Run(() => new StdioProxy(new DaemonClient(identity, paths), _proxyStdout).RunAsync(_proxyStdin, _stopping.Token));
            await Task.CompletedTask;
        }

        private async Task AcceptAsync()
        {
            try
            {
                while (true)
                {
                    Socket socket = await _listener.AcceptAsync(_stopping.Token);
                    await _connections.Writer.WriteAsync(new FakeConnection(new NetworkStream(socket, ownsSocket: true)));
                }
            }
            catch (Exception exception) when (exception is OperationCanceledException or SocketException or ObjectDisposedException)
            {
                _connections.Writer.TryComplete();
            }
        }
    }

    private sealed class FakeConnection(NetworkStream stream) : IDisposable
    {
        private readonly StreamReader _reader = new(stream, new UTF8Encoding(false), leaveOpen: true);
        private readonly SemaphoreSlim _writeLock = new(1, 1);

        public async Task<string> ReadLineAsync()
        {
            string? line = await TryReadLineAsync().WaitAsync(TimeSpan.FromSeconds(10));
            Assert.NotNull(line);
            return line;
        }

        public async Task<string?> TryReadLineAsync()
        {
            try
            {
                return await _reader.ReadLineAsync();
            }
            catch (Exception exception) when (exception is IOException or ObjectDisposedException)
            {
                return null;
            }
        }

        public async Task WriteLineAsync(string line)
        {
            await _writeLock.WaitAsync();
            try
            {
                await stream.WriteAsync(Encoding.UTF8.GetBytes(line + "\n"));
            }
            catch (Exception exception) when (exception is IOException or ObjectDisposedException)
            {
                // The proxy closed this connection.
            }
            finally
            {
                _writeLock.Release();
            }
        }

        public void Dispose()
        {
            _reader.Dispose();
            stream.Dispose();
        }
    }
}
