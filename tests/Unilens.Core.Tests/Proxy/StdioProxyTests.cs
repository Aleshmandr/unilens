using System.Globalization;
using System.IO.Pipes;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Unilens.Daemon;
using Unilens.Instances;
using Unilens.Projects;
using Unilens.Proxy;
using Unilens.Tests.Infrastructure;

namespace Unilens.Tests.Proxy;

/// <summary>
/// The stdio proxy against fake daemons: one that drops its connection, as a daemon that stops does, and the daemons of
/// the projects a Claude Code session moves into.
/// </summary>
public sealed class StdioProxyTests
{
    private const string Initialize = """{"jsonrpc":"2.0","id":0,"method":"initialize","params":{}}""";
    private const string Initialized = """{"jsonrpc":"2.0","method":"notifications/initialized"}""";

    // What Claude Code sends on MCP 2026-07-28: no initialize, every request with the client's _meta.
    private const string ClaudeCodeMeta =
        """{"io.modelcontextprotocol/protocolVersion":"2026-07-28","io.modelcontextprotocol/clientInfo":{"name":"claude-code","version":"2.1.339"},"io.modelcontextprotocol/clientCapabilities":{"roots":{"listChanged":true}}}""";

    private const string Listen =
        $$$$"""{"jsonrpc":"2.0","id":"listen:0","method":"subscriptions/listen","params":{"_meta":{{{{ClaudeCodeMeta}}}},"notifications":{"toolsListChanged":true}}}""";

    private const string Acknowledged =
        """{"jsonrpc":"2.0","method":"notifications/subscriptions/acknowledged","params":{"notifications":{"toolsListChanged":true},"_meta":{"io.modelcontextprotocol/subscriptionId":"listen:0"}}}""";

    [Fact(Timeout = TestTimeouts.Connection)]
    public async Task FailsTheRequestsOfALostDaemonOnceAndWarnsWhenAChangeMayHaveBeenWritten()
    {
        await using ProxyHarness harness = await ProxyHarness.StartAsync(TestContext.Current.CancellationToken);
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

    [Fact(Timeout = TestTimeouts.Connection)]
    public async Task ForwardsTheReplayedInitializeAnswerWhenTheLostDaemonNeverAnswered()
    {
        await using ProxyHarness harness = await ProxyHarness.StartAsync(TestContext.Current.CancellationToken);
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

    [Fact(Timeout = TestTimeouts.Connection)]
    public async Task AnswersEveryRequestSentWhileReconnectingExactlyOnce()
    {
        await using ProxyHarness harness = await ProxyHarness.StartAsync(TestContext.Current.CancellationToken);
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
        // The client reads while it sends, as an MCP client does. The proxy takes no requests while it fails those of the
        // lost daemon, and a pipe holds 4 KB on Windows: a client that read only after sending would wait for the proxy
        // to take its requests while the proxy waited for the client to read the failures.
        Task<Dictionary<string, int>> reading = Task.Run(async () =>
        {
            Dictionary<string, int> answers = [];
            while (answers.Count < Count)
            {
                using JsonDocument response = JsonDocument.Parse(await harness.ReadLineAsync());
                string id = response.RootElement.GetProperty("id").GetRawText();
                answers[id] = answers.GetValueOrDefault(id) + 1;
            }

            return answers;
        }, TestContext.Current.CancellationToken);
        Task sending = Task.Run(async () =>
        {
            for (int id = 1; id <= Count; id++)
            {
                await harness.SendAsync(Call(id, "find_symbol", """{"query":"A"}"""));
            }
        }, TestContext.Current.CancellationToken);

        // A failed read ends the test at once with its own error: with nobody reading, a send blocks in a write to the
        // full pipe that no token interrupts, as Windows anonymous pipes are synchronous.
        await await Task.WhenAny(sending, reading);
        await sending;
        await firstDaemon;
        Dictionary<string, int> answers = await reading;

        // A second answer to any of them would arrive right after the first.
        await Task.Delay(300, TestContext.Current.CancellationToken);
        Assert.False(harness.HasPendingOutput, "a request was answered twice");
        Assert.All(answers.Values, count => Assert.Equal(1, count));
        Assert.False(answering.IsFaulted);
    }

    [Fact(Timeout = TestTimeouts.Connection)]
    public async Task AsksClaudeCodeForItsRootsAndForwardsTheCallWithoutThem()
    {
        await using ProxyHarness harness = await ProxyHarness.StartAsync(TestContext.Current.CancellationToken);
        FakeConnection daemon = await harness.ListenAsync(harness.A);

        await harness.CallFromFolderAsync(1, "find_symbol", """{"query":"A"}""", harness.A.Identity.ProjectRoot);

        using JsonDocument forwarded = JsonDocument.Parse(await daemon.ReadLineAsync());
        JsonElement parameters = forwarded.RootElement.GetProperty("params");
        Assert.Equal(2, forwarded.RootElement.GetProperty("id").GetInt32());
        Assert.False(parameters.TryGetProperty("requestState", out _));
        Assert.False(parameters.TryGetProperty("inputResponses", out _));
        Assert.Equal("A", parameters.GetProperty("arguments").GetProperty("query").GetString());
        Assert.Equal("claude-code", parameters.GetProperty("_meta").GetProperty("io.modelcontextprotocol/clientInfo").GetProperty("name").GetString());

        // The session is still in the project it started in: the answer goes to the client as it came.
        await daemon.WriteLineAsync(Result(2, "found"));
        Assert.Equal(Result(2, "found"), await harness.ReadLineAsync());
    }

    [Fact(Timeout = TestTimeouts.Connection)]
    public async Task LeavesTheCallsOfOtherClientsAndTheDaemonsOwnInputRequestsAlone()
    {
        await using ProxyHarness harness = await ProxyHarness.StartAsync(TestContext.Current.CancellationToken);
        FakeConnection daemon = await harness.InitializeAsync();
        string[] calls =
        [
            Call(1, "find_symbol", """{"query":"A"}"""),
            ClaudeCodeCall(2, "find_symbol", """{"query":"A"}""", ClaudeCodeMeta.Replace("claude-code", "other-client", StringComparison.Ordinal)),
            ClaudeCodeCall(3, "find_symbol", """{"query":"A"}""", ClaudeCodeMeta.Replace("\"roots\":{\"listChanged\":true}", "\"sampling\":{}", StringComparison.Ordinal)),
            ClaudeCodeCall(4, "find_symbol", """{"query":"A"}""", ClaudeCodeMeta.Replace("2026-07-28", "2025-11-25", StringComparison.Ordinal)),
            ClaudeCodeCall(5, "find_symbol", """{"query":"A"}""").Replace("\"_meta\":", "\"requestState\":\"the daemon's\",\"_meta\":", StringComparison.Ordinal),
        ];

        foreach (string call in calls)
        {
            await harness.SendAsync(call);
            Assert.Equal(call, await daemon.ReadLineAsync());
        }
    }

    [Fact(Timeout = TestTimeouts.Connection)]
    public async Task MovesToTheDaemonOfTheProjectTheSessionMovesInto()
    {
        await using ProxyHarness harness = await ProxyHarness.StartAsync(TestContext.Current.CancellationToken);
        FakeDaemon b = harness.AddDaemon("B");
        FakeConnection a = await harness.ListenAsync(harness.A);

        // A call the first daemon still runs when the session moves.
        await harness.SendAsync(Call(1, "find_references", """{"symbol":"A"}"""));
        Assert.Contains("find_references", await a.ReadLineAsync(), StringComparison.Ordinal);

        await harness.CallFromFolderAsync(2, "find_symbol", """{"query":"B"}""", b.Identity.ProjectRoot);

        // The new daemon holds the client's subscription from now on.
        FakeConnection connection = await b.NextConnectionAsync();
        Assert.Equal(Listen, await connection.ReadLineAsync());

        using (JsonDocument failure = JsonDocument.Parse(await harness.ReadLineAsync()))
        {
            Assert.Equal(1, failure.RootElement.GetProperty("id").GetInt32());
            Assert.Contains("send it again", failure.RootElement.GetProperty("error").GetProperty("message").GetString(), StringComparison.Ordinal);
        }

        using (JsonDocument changed = JsonDocument.Parse(await harness.ReadLineAsync()))
        {
            Assert.Equal("notifications/tools/list_changed", changed.RootElement.GetProperty("method").GetString());
            Assert.Equal("listen:0", changed.RootElement.GetProperty("params").GetProperty("_meta").GetProperty("io.modelcontextprotocol/subscriptionId").GetString());
        }

        Assert.Null(await a.TryReadLineAsync().WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));

        Assert.Contains("\"query\":\"B\"", await connection.ReadLineAsync(), StringComparison.Ordinal);
        // The client has its acknowledgement: the replayed subscription's is dropped.
        await connection.WriteLineAsync(Acknowledged);
        await connection.WriteLineAsync(Result(3, "found in B"));
        string[] texts = Texts(await harness.ReadLineAsync(), 3);
        Assert.Equal(2, texts.Length);
        Assert.StartsWith("The session moved into another folder", texts[0], StringComparison.Ordinal);
        Assert.Contains(ProjectInstructions.For(b.Identity.ProjectRoot), texts[0], StringComparison.Ordinal);
        Assert.Equal("found in B", texts[1]);

        // Later results say which project answers, since the session's instructions name the first one.
        await harness.CallFromFolderAsync(4, "find_symbol", """{"query":"B"}""", b.Identity.ProjectRoot);
        Assert.Contains("\"id\":5", await connection.ReadLineAsync(), StringComparison.Ordinal);
        await connection.WriteLineAsync(Result(5, "found again"));
        Assert.Equal(
            [$"Unilens serves the Unity project at {b.Identity.ProjectRoot}; tool paths are relative to it.", "found again"],
            Texts(await harness.ReadLineAsync(), 5));
    }

    [Fact(Timeout = TestTimeouts.Connection)]
    public async Task KeepsTheProjectAndSaysSoOnceWhenTheSessionMovesOutOfIt()
    {
        await using ProxyHarness harness = await ProxyHarness.StartAsync(TestContext.Current.CancellationToken);
        FakeConnection daemon = await harness.ListenAsync(harness.A);
        string folder = harness.Folder("Notes");

        await harness.CallFromFolderAsync(1, "find_symbol", """{"query":"A"}""", folder);
        Assert.Contains("\"id\":2", await daemon.ReadLineAsync(), StringComparison.Ordinal);
        await daemon.WriteLineAsync(Result(2, "found"));
        string[] texts = Texts(await harness.ReadLineAsync(), 2);
        Assert.Contains($"The session's folder is now {folder}, which is not in one Unity project", texts[0], StringComparison.Ordinal);
        Assert.Contains(harness.A.Identity.ProjectRoot, texts[0], StringComparison.Ordinal);
        Assert.Equal("found", texts[1]);

        await harness.CallFromFolderAsync(3, "find_symbol", """{"query":"A"}""", folder);
        Assert.Contains("\"id\":4", await daemon.ReadLineAsync(), StringComparison.Ordinal);
        await daemon.WriteLineAsync(Result(4, "found"));
        Assert.Equal(Result(4, "found"), await harness.ReadLineAsync());
    }

    [Fact(Timeout = TestTimeouts.Connection)]
    public async Task AnswersTheCallsOfAProjectWhoseDaemonCannotBeReachedAndTriesAgainLater()
    {
        await using ProxyHarness harness = await ProxyHarness.StartAsync(TestContext.Current.CancellationToken);
        FakeConnection a = await harness.ListenAsync(harness.A);
        string c = harness.Project("C");

        await harness.CallFromFolderAsync(1, "rename_symbol", """{"symbol":"A","newName":"B"}""", c);
        AssertUnreachable(await harness.ReadLineAsync(), 2, c);

        // The call never reached the project the session left: the next request the first daemon gets is a later one.
        await harness.SendAsync("""{"jsonrpc":"2.0","id":3,"method":"tools/list","params":{}}""");
        Assert.Contains("\"id\":3", await a.ReadLineAsync(), StringComparison.Ordinal);
        await a.WriteLineAsync("""{"jsonrpc":"2.0","id":3,"result":{"tools":[]}}""");
        await harness.ReadLineAsync();

        // Its daemon is there now, but it is tried again only after the delay.
        FakeDaemon daemon = harness.AddDaemon("C");
        await harness.CallFromFolderAsync(4, "find_symbol", """{"query":"C"}""", c);
        AssertUnreachable(await harness.ReadLineAsync(), 5, c);

        harness.Advance(ProxyHarness.RetryDelay);
        await harness.CallFromFolderAsync(6, "find_symbol", """{"query":"C"}""", c);
        FakeConnection connection = await daemon.NextConnectionAsync();
        Assert.Equal(Listen, await connection.ReadLineAsync());
        Assert.Contains("notifications/tools/list_changed", await harness.ReadLineAsync(), StringComparison.Ordinal);
        Assert.Contains("\"id\":7", await connection.ReadLineAsync(), StringComparison.Ordinal);
    }

    [Fact(Timeout = TestTimeouts.Connection)]
    public async Task LeavesTheFallbackForTheDaemonOfTheProjectTheSessionMovesInto()
    {
        await using ProxyHarness harness = await ProxyHarness.StartAsync(TestContext.Current.CancellationToken, StartIn.Folder);
        FakeDaemon b = harness.AddDaemon("B");
        await harness.SendAsync(Listen);
        Assert.Contains("notifications/subscriptions/acknowledged", await harness.ReadLineAsync(), StringComparison.Ordinal);

        // The fallback serves the session's folder, which has no project.
        await harness.CallFromFolderAsync(1, "workspace_status", "{}", harness.SessionFolder);
        Assert.Contains($"No Unity project found in {harness.SessionFolder}", Texts(await harness.ReadLineAsync(), 2)[0], StringComparison.Ordinal);

        // A folder without a project changes what it says.
        string notes = harness.Folder("Notes");
        await harness.CallFromFolderAsync(3, "workspace_status", "{}", notes);
        Assert.Contains($"No Unity project found in {notes}", Texts(await harness.ReadLineAsync(), 4)[0], StringComparison.Ordinal);

        await harness.CallFromFolderAsync(5, "find_symbol", """{"query":"B"}""", b.Identity.ProjectRoot);
        FakeConnection connection = await b.NextConnectionAsync();
        Assert.Equal(Listen, await connection.ReadLineAsync());
        Assert.Contains("notifications/tools/list_changed", await harness.ReadLineAsync(), StringComparison.Ordinal);
        Assert.Contains("\"id\":6", await connection.ReadLineAsync(), StringComparison.Ordinal);
        await connection.WriteLineAsync(Acknowledged);
        await connection.WriteLineAsync(Result(6, "found in B"));
        string[] texts = Texts(await harness.ReadLineAsync(), 6);
        Assert.Contains(ProjectInstructions.For(b.Identity.ProjectRoot), texts[0], StringComparison.Ordinal);
        Assert.Equal("found in B", texts[1]);
    }

    [Fact(Timeout = TestTimeouts.Connection)]
    public async Task TriesTheDaemonOfTheStartProjectAgainAndSaysSoWhenItAnswers()
    {
        await using ProxyHarness harness = await ProxyHarness.StartAsync(TestContext.Current.CancellationToken, StartIn.ProjectWithoutDaemon);
        await harness.SendAsync(Listen);
        Assert.Contains("notifications/subscriptions/acknowledged", await harness.ReadLineAsync(), StringComparison.Ordinal);

        // Until the delay has passed, the fallback answers with the reason.
        FakeDaemon daemon = harness.AddDaemon("A");
        await harness.CallFromFolderAsync(1, "workspace_status", "{}", harness.SessionFolder);
        Assert.Contains($"could not start or reach its daemon for the Unity project at {harness.SessionFolder}", Texts(await harness.ReadLineAsync(), 2)[0], StringComparison.Ordinal);

        harness.Advance(ProxyHarness.RetryDelay);
        await harness.CallFromFolderAsync(3, "find_symbol", """{"query":"A"}""", harness.SessionFolder);
        FakeConnection connection = await daemon.NextConnectionAsync();
        Assert.Equal(Listen, await connection.ReadLineAsync());
        Assert.Contains("notifications/tools/list_changed", await harness.ReadLineAsync(), StringComparison.Ordinal);
        Assert.Contains("\"id\":4", await connection.ReadLineAsync(), StringComparison.Ordinal);
        await connection.WriteLineAsync(Result(4, "found in A"));
        string[] texts = Texts(await harness.ReadLineAsync(), 4);
        Assert.StartsWith("Unilens has now started for the session's Unity project", texts[0], StringComparison.Ordinal);
        Assert.Contains(ProjectInstructions.For(daemon.Identity.ProjectRoot), texts[0], StringComparison.Ordinal);
        Assert.Equal("found in A", texts[1]);
    }

    [Fact(Timeout = TestTimeouts.Connection)]
    public async Task AnswersARetryItCannotRewriteAndKeepsServing()
    {
        await using ProxyHarness harness = await ProxyHarness.StartAsync(TestContext.Current.CancellationToken);
        FakeConnection daemon = await harness.ListenAsync(harness.A);

        // Valid JSON that a JSON tree cannot write back: a lone surrogate.
        await harness.CallFromFolderAsync(1, "find_symbol", """{"query":"A\ud83d"}""", harness.SessionFolder);
        using (JsonDocument response = JsonDocument.Parse(await harness.ReadLineAsync()))
        {
            Assert.Equal(2, response.RootElement.GetProperty("id").GetInt32());
            Assert.Equal(-32602, response.RootElement.GetProperty("error").GetProperty("code").GetInt32());
        }

        await harness.CallFromFolderAsync(3, "find_symbol", """{"query":"A"}""", harness.SessionFolder);
        Assert.Contains("\"id\":4", await daemon.ReadLineAsync(), StringComparison.Ordinal);
        await daemon.WriteLineAsync(Result(4, "found"));
        Assert.Equal(Result(4, "found"), await harness.ReadLineAsync());
    }

    [Fact(Timeout = TestTimeouts.Connection)]
    public async Task KeepsServingWhenACallHoldsTextThatIsNotValidUnicode()
    {
        await using ProxyHarness harness = await ProxyHarness.StartAsync(TestContext.Current.CancellationToken);
        FakeConnection daemon = await harness.InitializeAsync();
        string[] calls =
        [
            ClaudeCodeCall(1, "find_symbol", "{}", ClaudeCodeMeta.Replace("2026-07-28", "2026-07-28\\ud800", StringComparison.Ordinal)),
            ClaudeCodeCall(2, "find_symbol", "{}", ClaudeCodeMeta.Replace("claude-code", "claude-code\\ud800", StringComparison.Ordinal)),
            ClaudeCodeCall(3, "find_symbol", "{}").Replace("\"_meta\":", "\"requestState\":\"\\ud800\",\"_meta\":", StringComparison.Ordinal),
            """{"jsonrpc":"2.0","id":4,"method":"tools/call","params":{"name":"find_symbol\ud800","arguments":{}}}""",
            """{"jsonrpc":"2.0","id":5,"method":"tools/call","params":{"name":5,"arguments":{}}}""",
        ];

        foreach (string call in calls)
        {
            await harness.SendAsync(call);
            Assert.Equal(call, await daemon.ReadLineAsync());
            int id = StdioProxy.Inspect(call).Id is { } raw ? int.Parse(raw, CultureInfo.InvariantCulture) : 0;
            await daemon.WriteLineAsync(Result(id, "answered"));
            Assert.Equal(Result(id, "answered"), await harness.ReadLineAsync());
        }
    }

    [Fact(Timeout = TestTimeouts.Connection)]
    public async Task MatchesAnAnswerWhoseIdTheServerEscapedAnotherWay()
    {
        await using ProxyHarness harness = await ProxyHarness.StartAsync(TestContext.Current.CancellationToken, StartIn.Folder);
        await harness.SendAsync("""{"jsonrpc":"2.0","id":"a+b<é>","method":"initialize","params":{"protocolVersion":"2025-06-18","capabilities":{},"clientInfo":{"name":"test","version":"1"}}}""");

        // The fallback's SDK writes the id back escaped its own way.
        using JsonDocument response = JsonDocument.Parse(await harness.ReadLineAsync());
        Assert.Equal("a+b<é>", response.RootElement.GetProperty("id").GetString());
        Assert.Equal("unilens", response.RootElement.GetProperty("result").GetProperty("serverInfo").GetProperty("name").GetString());

        // It reads a number id as an integer and writes it back as one.
        await harness.SendAsync("""{"jsonrpc":"2.0","id":-0,"method":"ping"}""");
        using JsonDocument pong = JsonDocument.Parse(await harness.ReadLineAsync());
        Assert.Equal(0, pong.RootElement.GetProperty("id").GetInt32());
    }

    private static string Call(int id, string tool, string arguments) =>
        $$$"""{"jsonrpc":"2.0","id":{{{id}}},"method":"tools/call","params":{"name":"{{{tool}}}","arguments":{{{arguments}}}}}""";

    private static string ClaudeCodeCall(int id, string tool, string arguments, string meta = ClaudeCodeMeta) =>
        $$$"""{"jsonrpc":"2.0","id":{{{id}}},"method":"tools/call","params":{"name":"{{{tool}}}","arguments":{{{arguments}}},"_meta":{{{meta}}}}}""";

    /// <summary>The call sent again with the session's roots, as Claude Code answers the proxy's input request.</summary>
    private static string ClaudeCodeCallWithRoots(int id, string tool, string arguments, string folder)
    {
        string uri = JsonSerializer.Serialize(new Uri(folder).AbsoluteUri);
        return $$$"""{"jsonrpc":"2.0","id":{{{id}}},"method":"tools/call","params":{"name":"{{{tool}}}","arguments":{{{arguments}}},"_meta":{{{ClaudeCodeMeta}}},"inputResponses":{"roots":{"roots":[{"uri":{{{uri}}}}]}},"requestState":"{{{SessionRoots.RequestState}}}"}}""";
    }

    private static string Result(int id, string text) =>
        $$$"""{"jsonrpc":"2.0","id":{{{id}}},"result":{"content":[{"type":"text","text":"{{{text}}}"}],"resultType":"complete"}}""";

    /// <summary>The texts of a tool result with <paramref name="id"/>.</summary>
    private static string[] Texts(string line, int id)
    {
        using JsonDocument response = JsonDocument.Parse(line);
        Assert.Equal(id, response.RootElement.GetProperty("id").GetInt32());
        return [.. response.RootElement.GetProperty("result").GetProperty("content").EnumerateArray().Select(item => item.GetProperty("text").GetString()!)];
    }

    private static void AssertUnreachable(string line, int id, string root)
    {
        using JsonDocument response = JsonDocument.Parse(line);
        Assert.Equal(id, response.RootElement.GetProperty("id").GetInt32());
        JsonElement result = response.RootElement.GetProperty("result");
        Assert.True(result.GetProperty("isError").GetBoolean());
        Assert.Contains(
            $"could not start or reach its daemon for the Unity project at {root}",
            result.GetProperty("content")[0].GetProperty("text").GetString(),
            StringComparison.Ordinal);
    }

    private sealed class ProxyHarness : IAsyncDisposable
    {
        private readonly string _folder;
        private readonly string _projects;
        private readonly InstancePaths _paths;
        private readonly List<FakeDaemon> _daemons = [];
        private readonly AnonymousPipeServerStream _stdin = new(PipeDirection.Out);
        private readonly AnonymousPipeClientStream _proxyStdin;
        private readonly AnonymousPipeServerStream _proxyStdout = new(PipeDirection.Out);
        private readonly AnonymousPipeClientStream _stdout;
        private readonly StreamReader _stdoutReader;
        private readonly CancellationTokenSource _stopping = new();
        // The test's own: cancelled when the test runs past its timeout.
        private readonly CancellationToken _testCancellation;
        private Task<string?>? _pendingRead;
        private Task<int>? _proxy;
        // The proxy's clock, which only the test moves on.
        private long _now = Environment.TickCount64;

        private ProxyHarness(string folder, CancellationToken testCancellation)
        {
            _folder = folder;
            // Spelled as the proxy spells a project's root: macOS has the temporary folder behind a link. The sockets keep
            // the shorter spelling.
            _projects = PathUtilities.GetRealCase(PathUtilities.ResolveLinks(folder));
            _testCancellation = testCancellation;
            _paths = new InstancePaths(Path.Combine(_folder, "state"), Path.Combine(_folder, "sockets"));
            _proxyStdin = new AnonymousPipeClientStream(PipeDirection.In, _stdin.ClientSafePipeHandle);
            _stdout = new AnonymousPipeClientStream(PipeDirection.In, _proxyStdout.ClientSafePipeHandle);
            _stdoutReader = new StreamReader(_stdout, new UTF8Encoding(false));
        }

        /// <summary>The daemon of project A, which the proxy serves first unless it starts with the fallback.</summary>
        public FakeDaemon A => _daemons[0];

        /// <summary>How long the proxy leaves a daemon that could not be reached before it tries again.</summary>
        public static TimeSpan RetryDelay { get; } = TimeSpan.FromSeconds(30);

        /// <summary>The folder the session starts in.</summary>
        public string SessionFolder { get; private set; } = string.Empty;

        public bool HasPendingOutput
        {
            get
            {
                _pendingRead ??= _stdoutReader.ReadLineAsync();
                return _pendingRead.IsCompleted;
            }
        }

        /// <summary>A proxy for a session that starts in project A, by default with A's daemon running.</summary>
        public static Task<ProxyHarness> StartAsync(CancellationToken testCancellation, StartIn startIn = StartIn.Project)
        {
            // Short: macOS limits socket paths to 104 bytes.
            ProxyHarness harness = new(Directory.CreateTempSubdirectory("ulp-").FullName, testCancellation);
            harness.Start(startIn);
            return Task.FromResult(harness);
        }

        /// <summary>Moves the proxy's clock on.</summary>
        public void Advance(TimeSpan time) => Interlocked.Add(ref _now, (long)time.TotalMilliseconds);

        /// <summary>Creates the smallest folder Unilens takes for a Unity project and returns its root.</summary>
        public string Project(string name)
        {
            string root = Folder(name);
            Directory.CreateDirectory(Path.Combine(root, "Assets"));
            Directory.CreateDirectory(Path.Combine(root, "ProjectSettings"));
            File.WriteAllText(Path.Combine(root, "ProjectSettings", "ProjectVersion.txt"), "m_EditorVersion: 6000.0.0f1\n");
            return root;
        }

        public string Folder(string name)
        {
            string folder = Path.Combine(_projects, name);
            Directory.CreateDirectory(folder);
            return folder;
        }

        /// <summary>A fake daemon of project <paramref name="name"/>, listening where the proxy looks for it.</summary>
        public FakeDaemon AddDaemon(string name)
        {
            FakeDaemon daemon = new(DaemonIdentity.Create(Project(name)), _paths, _stopping.Token, _testCancellation);
            _daemons.Add(daemon);
            return daemon;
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

        /// <summary>Starts as Claude Code does on MCP 2026-07-28: with a subscription that the daemon acknowledges.</summary>
        public async Task<FakeConnection> ListenAsync(FakeDaemon daemon)
        {
            FakeConnection connection = await daemon.NextConnectionAsync();
            await SendAsync(Listen);
            Assert.Equal(Listen, await connection.ReadLineAsync());
            await connection.WriteLineAsync(Acknowledged);
            Assert.Equal(Acknowledged, await ReadLineAsync());
            return connection;
        }

        /// <summary>
        /// Sends a tool call as Claude Code does in a session in <paramref name="folder"/>: the proxy asks for the session's
        /// roots, and the call comes again, with the next id, carrying them.
        /// </summary>
        public async Task CallFromFolderAsync(int id, string tool, string arguments, string folder)
        {
            await SendAsync(ClaudeCodeCall(id, tool, arguments));
            using (JsonDocument asked = JsonDocument.Parse(await ReadLineAsync()))
            {
                Assert.Equal(id, asked.RootElement.GetProperty("id").GetInt32());
                JsonElement result = asked.RootElement.GetProperty("result");
                Assert.Equal("input_required", result.GetProperty("resultType").GetString());
                Assert.Equal("roots/list", result.GetProperty("inputRequests").GetProperty("roots").GetProperty("method").GetString());
                Assert.Equal(SessionRoots.RequestState, result.GetProperty("requestState").GetString());
            }

            await SendAsync(ClaudeCodeCallWithRoots(id + 1, tool, arguments, folder));
        }

        public Task<FakeConnection> NextConnectionAsync() => A.NextConnectionAsync();

        /// <summary>Plays the daemons of project A after the first: answers initialize and every tool call.</summary>
        public async Task AnswerEveryCallOnLaterConnectionsAsync()
        {
            await foreach (FakeConnection connection in A.Connections.ReadAllAsync(_stopping.Token))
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
            await _stdin.WriteAsync(Encoding.UTF8.GetBytes(line + "\n"), _testCancellation);
            await _stdin.FlushAsync(_testCancellation);
        }

        public async Task<string> ReadLineAsync()
        {
            // The read stays in the field until it completes: a StreamReader refuses a new read while one is in flight,
            // so the next read, or the drain on dispose, continues one that timed out.
            _pendingRead ??= _stdoutReader.ReadLineAsync();
            string? line = await _pendingRead.WaitAsync(TimeSpan.FromSeconds(10), _testCancellation);
            _pendingRead = null;
            Assert.NotNull(line);
            return line;
        }

        public async ValueTask DisposeAsync()
        {
            // The end of input stops the proxy. What it still writes is read and dropped: after a test that failed before
            // reading every answer, the proxy may wait on a write to the full pipe and would not stop.
            _stdin.Dispose();
            Task draining = DrainOutputAsync();
            if (_proxy is not null)
            {
                await _proxy.WaitAsync(TimeSpan.FromSeconds(10));
            }

            await _stopping.CancelAsync();
            foreach (FakeDaemon daemon in _daemons)
            {
                await daemon.DisposeAsync();
            }

            _proxyStdout.Dispose();
            // Without throwing: an exception from a disposal replaces the test's own failure, which is the one to report.
            await Task.WhenAny(draining, Task.Delay(TimeSpan.FromSeconds(10)));
            _stdoutReader.Dispose();
            _proxyStdin.Dispose();
            _stopping.Dispose();
            Directory.Delete(_folder, recursive: true);
        }

        /// <summary>
        /// Reads the proxy's output until it closes, starting with the read that <see cref="HasPendingOutput"/> or a
        /// timed-out <see cref="ReadLineAsync"/> left in flight.
        /// </summary>
        private async Task DrainOutputAsync()
        {
            try
            {
                Task<string?> read = _pendingRead ?? _stdoutReader.ReadLineAsync();
                _pendingRead = null;
                while (await read is not null)
                {
                    read = _stdoutReader.ReadLineAsync();
                }
            }
            catch (Exception exception) when (exception is IOException or InvalidOperationException or ObjectDisposedException)
            {
                // Only after a test that failed while reading (a read that ended in an error, or one it still runs): the
                // test's own failure is the one to report.
            }
        }

        private void Start(StartIn startIn)
        {
            Assert.True(_paths.TryCreateSocketDirectory(out string? problem), problem);
            ProxyTarget start;
            if (startIn == StartIn.Folder)
            {
                SessionFolder = Folder("Empty");
                start = ProxyTarget.ForFallback(FallbackServer.DescribeMissingProject(ProjectRootLocator.Discover(SessionFolder)), instructions: null);
            }
            else
            {
                DaemonIdentity identity = startIn == StartIn.Project ? AddDaemon("A").Identity : DaemonIdentity.Create(Project("A"));
                SessionFolder = identity.ProjectRoot;
                start = ProxyTarget.ForDaemon(CreateClient(identity));
            }

            StdioProxy proxy = new(start, SessionFolder, CreateClient, _proxyStdout) { RetryDelay = RetryDelay, Clock = () => Interlocked.Read(ref _now) };
            _proxy = Task.Run(() => proxy.RunAsync(_proxyStdin, _stopping.Token));
        }

        // Never starts a daemon: a project without a fake one cannot be reached.
        private DaemonClient CreateClient(DaemonIdentity identity) => new(identity, _paths) { ExecutablePath = null };
    }

    private enum StartIn
    {
        /// <summary>Project A, whose daemon runs.</summary>
        Project,

        /// <summary>Project A, whose daemon cannot be reached until the test adds it.</summary>
        ProjectWithoutDaemon,

        /// <summary>A folder without a project: the proxy serves the fallback.</summary>
        Folder,
    }

    private sealed class FakeDaemon : IAsyncDisposable
    {
        private readonly Socket _listener = new(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        private readonly Channel<FakeConnection> _connections = Channel.CreateUnbounded<FakeConnection>();
        private readonly CancellationToken _testCancellation;
        private readonly Task _acceptLoop;

        public FakeDaemon(DaemonIdentity identity, InstancePaths paths, CancellationToken stopping, CancellationToken testCancellation)
        {
            Identity = identity;
            _testCancellation = testCancellation;
            _listener.Bind(new UnixDomainSocketEndPoint(paths.SocketPath(identity.Id)));
            _listener.Listen(8);
            _acceptLoop = AcceptAsync(stopping);
        }

        public DaemonIdentity Identity { get; }

        public ChannelReader<FakeConnection> Connections => _connections.Reader;

        public async Task<FakeConnection> NextConnectionAsync()
        {
            using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(_testCancellation);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            return await _connections.Reader.ReadAsync(timeout.Token);
        }

        public async ValueTask DisposeAsync()
        {
            _listener.Dispose();
            await _acceptLoop;
        }

        private async Task AcceptAsync(CancellationToken stopping)
        {
            try
            {
                while (true)
                {
                    Socket socket = await _listener.AcceptAsync(stopping);
                    await _connections.Writer.WriteAsync(new FakeConnection(new NetworkStream(socket, ownsSocket: true)), stopping);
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
