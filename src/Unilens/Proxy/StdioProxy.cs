using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Text.Json;
using ModelContextProtocol.Server;
using Unilens.Daemon;

namespace Unilens.Proxy;

/// <summary>
/// Copies newline-delimited JSON-RPC messages between this process's standard streams and the daemon socket. It
/// remembers the client's <c>initialize</c> request and <c>initialized</c> notification; when the daemon goes away it
/// fails the requests that daemon had received, connects to a new daemon, replays both messages (dropping the replayed
/// response when the client already has one) and continues, so the MCP client keeps its server.
/// </summary>
internal sealed class StdioProxy
{
    private const int MaxReconnectAttempts = 3;

    /// <summary>
    /// How long the proxy waits for the first daemon before it serves the fallback instead: well inside the 30 seconds
    /// Claude Code waits for a server to start, since a server that does not answer in time is skipped like one that
    /// failed (see <see cref="FallbackServer"/>). Starting a daemon and stopping an older one may take longer.
    /// </summary>
    internal static readonly TimeSpan FirstConnectTimeout = TimeSpan.FromSeconds(20);

    private const string ResendMessage = "The Unilens daemon stopped while handling this request; send it again.";

    private const string MayHaveWrittenMessage =
        "The Unilens daemon stopped while handling this request, so its result was lost. The change may already have been " +
        "written: check the files (for example with git diff) before running it again.";

    // The proxy and the daemon are one executable, so the daemon's tool attributes say which tools never change files.
    private static readonly Lazy<HashSet<string>> SafeToResendTools = new(FindSafeToResendTools);

    private readonly DaemonClient _client;
    private readonly Stream _stdout;
    private readonly SemaphoreSlim _stdoutLock = new(1, 1);
    private readonly SemaphoreSlim _connectionLock = new(1, 1);
    private readonly Lock _stateLock = new();
    // Each request in flight with the connection it was written to: only that connection's daemon can answer it.
    private readonly Dictionary<string, PendingRequest> _pending = new(StringComparer.Ordinal);
    private Connection? _connection;
    private string? _initializeLine;
    private string? _initializeId;
    private bool _initializeAnswered;
    private string? _initializedLine;
    private bool _closing;

    public StdioProxy(DaemonClient client, Stream stdout)
    {
        _client = client;
        _stdout = stdout;
    }

    public async Task<int> RunAsync(Stream stdin, CancellationToken cancellationToken)
    {
        if (!await ConnectAsync(FirstConnectTimeout, cancellationToken).ConfigureAwait(false))
        {
            string root = _client.Identity.ProjectRoot;
            string log = _client.Paths.LogFile(_client.Identity.Id);
            string? problem = _client.Paths.FindProblem();
            await Console.Error.WriteLineAsync($"unilens: cannot start or reach the daemon for {root} (log: {log}){(problem is null ? null : ". " + problem)}").ConfigureAwait(false);
            return await FallbackServer.RunAsync(
                $"Unilens could not start or reach its daemon for {root}, so it serves nothing in this session (daemon log: {log}).{(problem is null ? null : " " + problem)} " +
                    "After fixing the cause, reconnect the unilens server (/mcp in Claude Code) or start a new session.",
                $"Unilens could not start for the Unity project at {root} (log: {log}), so its tools are unavailable in this session: use grep and Read for C#.",
                stdin,
                _stdout,
                cancellationToken).ConfigureAwait(false);
        }

        using StreamReader reader = new(stdin, new UTF8Encoding(false));
        try
        {
            while (await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false) is { } line)
            {
                if (string.IsNullOrWhiteSpace(line))
                {
                    continue;
                }

                MessageInfo message = Inspect(line);
                Track(line, message);
                if (!await SendAsync(line, message, cancellationToken).ConfigureAwait(false))
                {
                    return 1;
                }
            }
        }
        catch (OperationCanceledException)
        {
            // The client closed the proxy.
        }

        lock (_stateLock)
        {
            _closing = true;
        }

        _connection?.Dispose();
        return 0;
    }

    private void Track(string line, MessageInfo message)
    {
        lock (_stateLock)
        {
            if (message.Method == "initialize")
            {
                _initializeLine = line;
                _initializeId = message.Id;
                _initializeAnswered = false;
            }
            else if (message.Method == "notifications/initialized")
            {
                _initializedLine = line;
            }
        }
    }

    private async Task<bool> SendAsync(string line, MessageInfo message, CancellationToken cancellationToken)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(line + "\n");
        string? requestId = message.Method is not null ? message.Id : null;
        for (int attempt = 0; attempt <= MaxReconnectAttempts; attempt++)
        {
            await _connectionLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            Connection? connection = _connection;
            _connectionLock.Release();
            if (connection is not null)
            {
                if (connection.HasReplayed(line))
                {
                    // The reconnect already sent the remembered initialize or initialized message to this daemon.
                    return true;
                }

                if (requestId is not null)
                {
                    // Before the write: a fast daemon may answer before the write returns.
                    lock (_stateLock)
                    {
                        _pending[requestId] = new PendingRequest(connection, message.MayChangeFiles);
                    }
                }

                try
                {
                    await connection.Stream.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
                    await connection.Stream.FlushAsync(cancellationToken).ConfigureAwait(false);
                    return true;
                }
                catch (Exception exception) when (exception is IOException or SocketException or ObjectDisposedException)
                {
                    // The line did not reach the daemon, which went away: send it to the next daemon, unless a reconnect
                    // has already answered it with an error. Never both.
                    if (requestId is not null && !TryTakeBack(requestId, connection))
                    {
                        return true;
                    }
                }
            }

            if (!await ReconnectAsync(connection, cancellationToken).ConfigureAwait(false))
            {
                return false;
            }
        }

        return false;
    }

    /// <summary>Removes a request from the pending ones if it is still pending on <paramref name="connection"/>.</summary>
    private bool TryTakeBack(string requestId, Connection connection)
    {
        lock (_stateLock)
        {
            if (_pending.TryGetValue(requestId, out PendingRequest? pending) && ReferenceEquals(pending.Connection, connection))
            {
                _pending.Remove(requestId);
                return true;
            }

            return false;
        }
    }

    private async Task<bool> ReconnectAsync(Connection? broken, CancellationToken cancellationToken)
    {
        await _connectionLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (broken is not null)
            {
                await FailPendingAsync(broken, cancellationToken).ConfigureAwait(false);
            }

            if (_connection is not null && !ReferenceEquals(_connection, broken))
            {
                return true;
            }

            _connection?.Dispose();
            _connection = null;
            for (int attempt = 0; attempt < MaxReconnectAttempts; attempt++)
            {
                if (await ConnectCoreAsync(replay: true, cancellationToken).ConfigureAwait(false))
                {
                    return true;
                }
            }

            await Console.Error.WriteLineAsync("unilens: lost the daemon and could not start a new one").ConfigureAwait(false);
            return false;
        }
        finally
        {
            _connectionLock.Release();
        }
    }

    private async Task<bool> ConnectAsync(TimeSpan timeout, CancellationToken cancellationToken)
    {
        await _connectionLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await ConnectCoreAsync(replay: false, cancellationToken, timeout).ConfigureAwait(false);
        }
        finally
        {
            _connectionLock.Release();
        }
    }

    private async Task<bool> ConnectCoreAsync(bool replay, CancellationToken cancellationToken, TimeSpan? timeout = null)
    {
        NetworkStream? stream = await ConnectOrStartAsync(timeout, cancellationToken).ConfigureAwait(false);
        if (stream is null)
        {
            return false;
        }

        Connection connection = new(stream);
        List<string> replayed = [];
        lock (_stateLock)
        {
            if (replay && _initializeLine is not null)
            {
                replayed.Add(_initializeLine);
                if (_initializedLine is not null)
                {
                    replayed.Add(_initializedLine);
                }

                if (_initializeAnswered)
                {
                    connection.DropResponseId = _initializeId;
                }
                else if (_initializeId is not null)
                {
                    // The client still waits for this answer (its daemon went away first): the new daemon gives it.
                    _pending[_initializeId] = new PendingRequest(connection, MayChangeFiles: false);
                }
            }

            connection.Replayed = replayed;
        }

        try
        {
            foreach (string line in replayed)
            {
                await stream.WriteAsync(Encoding.UTF8.GetBytes(line + "\n"), cancellationToken).ConfigureAwait(false);
            }

            await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is IOException or SocketException)
        {
            lock (_stateLock)
            {
                if (_initializeId is not null && _pending.TryGetValue(_initializeId, out PendingRequest? pending) && ReferenceEquals(pending.Connection, connection))
                {
                    _pending.Remove(_initializeId);
                }
            }

            connection.Dispose();
            return false;
        }

        _connection = connection;
        connection.ReadTask = Task.Run(() => PumpFromDaemonAsync(connection, cancellationToken), CancellationToken.None);
        return true;
    }

    /// <summary>A stream to a daemon, or <c>null</c> when none could be reached, also when <paramref name="timeout"/> ran out.</summary>
    private async Task<NetworkStream?> ConnectOrStartAsync(TimeSpan? timeout, CancellationToken cancellationToken)
    {
        if (timeout is not { } limit)
        {
            return await _client.ConnectOrStartAsync(cancellationToken).ConfigureAwait(false);
        }

        using CancellationTokenSource bounded = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        bounded.CancelAfter(limit);
        try
        {
            return await _client.ConnectOrStartAsync(bounded.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return null;
        }
    }

    private async Task PumpFromDaemonAsync(Connection connection, CancellationToken cancellationToken)
    {
        try
        {
            using StreamReader reader = new(connection.Stream, new UTF8Encoding(false), detectEncodingFromByteOrderMarks: false, leaveOpen: true);
            while (await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false) is { } line)
            {
                MessageInfo message = Inspect(line);
                if (message.Method is null && message.Id is { } id && !TakeResponse(connection, id))
                {
                    continue;
                }

                await WriteToClientAsync(line, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (Exception exception) when (exception is IOException or SocketException or ObjectDisposedException or OperationCanceledException)
        {
            // Handled below like the end of the stream.
        }

        bool closing;
        lock (_stateLock)
        {
            closing = _closing;
        }

        if (!closing && !cancellationToken.IsCancellationRequested)
        {
            await ReconnectAsync(connection, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Whether a response from <paramref name="connection"/> goes to the client: only the answer to a request this
    /// connection carries does. A request already failed because its daemon went away never gets a second answer, and the
    /// answer to a replayed <c>initialize</c> the client already has is dropped.
    /// </summary>
    private bool TakeResponse(Connection connection, string id)
    {
        lock (_stateLock)
        {
            if (connection.DropResponseId is not null && id == connection.DropResponseId)
            {
                connection.DropResponseId = null;
                return false;
            }

            if (!_pending.TryGetValue(id, out PendingRequest? pending) || !ReferenceEquals(pending.Connection, connection))
            {
                return false;
            }

            _pending.Remove(id);
            if (id == _initializeId)
            {
                _initializeAnswered = true;
            }

            return true;
        }
    }

    /// <summary>
    /// Answers with an error every request written to <paramref name="broken"/>, whose daemon went away. The client's
    /// <c>initialize</c> is left out: the reconnect replays it, and the new daemon answers it.
    /// </summary>
    private async Task FailPendingAsync(Connection broken, CancellationToken cancellationToken)
    {
        List<(string Id, bool MayChangeFiles)> failed = [];
        lock (_stateLock)
        {
            foreach ((string id, PendingRequest pending) in _pending)
            {
                if (ReferenceEquals(pending.Connection, broken))
                {
                    failed.Add((id, pending.MayChangeFiles));
                }
            }

            foreach ((string id, bool _) in failed)
            {
                _pending.Remove(id);
            }

            failed.RemoveAll(request => request.Id == _initializeId);
        }

        foreach ((string id, bool mayChangeFiles) in failed)
        {
            string message = JsonSerializer.Serialize(mayChangeFiles ? MayHaveWrittenMessage : ResendMessage);
            await WriteToClientAsync("{\"jsonrpc\":\"2.0\",\"id\":" + id + ",\"error\":{\"code\":-32603,\"message\":" + message + "}}", cancellationToken)
                .ConfigureAwait(false);
        }
    }

    private async Task WriteToClientAsync(string line, CancellationToken cancellationToken)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(line + "\n");
        await _stdoutLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await _stdout.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
            await _stdout.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _stdoutLock.Release();
        }
    }

    /// <summary>
    /// The method and the raw JSON id of a message (either may be <c>null</c>), and whether it is a tool call that may
    /// change files: a call of a tool that writes, without <c>preview: true</c>.
    /// </summary>
    internal static MessageInfo Inspect(string line)
    {
        try
        {
            using JsonDocument document = JsonDocument.Parse(line);
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return default;
            }

            string? method = root.TryGetProperty("method", out JsonElement methodElement) && methodElement.ValueKind == JsonValueKind.String
                ? methodElement.GetString()
                : null;
            string? id = root.TryGetProperty("id", out JsonElement idElement) && idElement.ValueKind is JsonValueKind.String or JsonValueKind.Number
                ? idElement.GetRawText()
                : null;
            return new MessageInfo(method, id, method == "tools/call" && MayChangeFiles(root));
        }
        catch (JsonException)
        {
            return default;
        }
    }

    private static bool MayChangeFiles(JsonElement request)
    {
        if (!request.TryGetProperty("params", out JsonElement parameters) || parameters.ValueKind != JsonValueKind.Object)
        {
            return true;
        }

        if (parameters.TryGetProperty("name", out JsonElement name) && name.GetString() is { } toolName && SafeToResendTools.Value.Contains(toolName))
        {
            return false;
        }

        // A preview reports what it would change and writes nothing.
        return !(parameters.TryGetProperty("arguments", out JsonElement arguments)
            && arguments.ValueKind == JsonValueKind.Object
            && arguments.TryGetProperty("preview", out JsonElement preview)
            && preview.ValueKind == JsonValueKind.True);
    }

    /// <summary>The tools that never change files: read-only or not destructive, as their attributes say.</summary>
    private static HashSet<string> FindSafeToResendTools()
    {
        HashSet<string> names = new(StringComparer.Ordinal);
        foreach (Type type in typeof(StdioProxy).Assembly.GetTypes().Where(t => t.GetCustomAttribute<McpServerToolTypeAttribute>() is not null))
        {
            foreach (MethodInfo method in type.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly))
            {
                if (method.GetCustomAttribute<McpServerToolAttribute>() is { Name: { } toolName } attribute && (attribute.ReadOnly || !attribute.Destructive))
                {
                    names.Add(toolName);
                }
            }
        }

        return names;
    }

    /// <summary>What the proxy needs to know of a JSON-RPC message.</summary>
    internal readonly record struct MessageInfo(string? Method, string? Id, bool MayChangeFiles);

    private sealed record PendingRequest(Connection Connection, bool MayChangeFiles);

    private sealed class Connection(NetworkStream stream) : IDisposable
    {
        public NetworkStream Stream { get; } = stream;

        /// <summary>The answer to drop: to a replayed <c>initialize</c> the client already has an answer to.</summary>
        public string? DropResponseId { get; set; }

        /// <summary>The remembered client messages the reconnect sent to this daemon.</summary>
        public IReadOnlyList<string> Replayed { get; set; } = [];

        public Task? ReadTask { get; set; }

        public bool HasReplayed(string line) => Replayed.Any(replayed => ReferenceEquals(replayed, line));

        public void Dispose() => Stream.Dispose();
    }
}
